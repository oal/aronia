using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Jobs;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>A job that beats its heartbeat itself and then succeeds.</summary>
public sealed class BeatingJob : IJob
{
    public static JobDefinition Definition => new("test.beating", null) { Description = "Beats once, then succeeds." };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await context.HeartbeatAsync(cancellationToken);
        return new JsonObject { ["beat"] = true };
    }
}

/// <summary>The M6-A verifier's findings, each with the test that failed before its fix.</summary>
public sealed class M6AFixTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool listen = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips().AddJob<BeatingJob>(),
            configuration: configuration, listen: listen);

    private static async Task<string> PublishImageAsync(AroniaTestHost host, string sha) =>
        await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" } });

    [Fact]
    public async Task The_blob_collector_keeps_a_blob_a_concurrent_write_is_referencing()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Takes a Postgres row lock (SQLite's twin has the same name in PlatformTests).");
        await using var host = await StartAsync();
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(300, 200), "lake.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        await Entries.CreateAsync(host, Entries.Author("Kari"));

        // A write that references the blob locks it (FOR KEY SHARE, as the domain core does) and hasn't committed yet.
        await using var writer = new NpgsqlConnection(host.ConnectionString);
        await writer.OpenAsync(Ct);
        await using var write = await writer.BeginTransactionAsync(Ct);
        await using (var lockBlob = new NpgsqlCommand("SELECT sha256 FROM aronia.blobs WHERE sha256 = $1 FOR KEY SHARE", writer, write) { Parameters = { new() { Value = sha } } })
        {
            await lockBlob.ExecuteScalarAsync(Ct);
        }
        await using (var reference = new NpgsqlCommand("UPDATE aronia.drafts SET data = data || jsonb_build_object('portrait', jsonb_build_object('blob', jsonb_build_object('sha256', $1::text)))", writer, write)
            { Parameters = { new() { Value = sha } } })
        {
            Assert.True(await reference.ExecuteNonQueryAsync(Ct) >= 1);
        }

        // The collector, which found the blob unreferenced, tries to delete it: it waits for the write...
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var collector = await storage.BeginAsync(Ct);
        var deleting = collector.Platform.DeleteUnreferencedBlobAsync(sha, host.Clock.GetUtcNow().AddDays(1), host.Clock.GetUtcNow(), Ct).AsTask();
        await Task.Delay(300, Ct);
        Assert.False(deleting.IsCompleted);
        await write.CommitAsync(Ct);
        // ...and then sees its reference.
        Assert.False(await deleting);
        await collector.CommitAsync(Ct);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.blobs WHERE sha256 = $1", sha));
    }

    [Fact]
    public async Task Two_workers_claiming_runs_of_one_concurrency_key_at_the_same_time_get_one()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var job = scheduler.Find("test.beating")!;
        await using (var session = await storage.BeginAsync(Ct))
        {
            await scheduler.QueueAsync(session, job, Aronia.Operations.Actor.System.ToRef(), null, Ct);
            await scheduler.QueueAsync(session, job, Aronia.Operations.Actor.System.ToRef(), null, Ct);
            await session.CommitAsync(Ct);
        }
        var now = host.Clock.GetUtcNow();
        await using var first = await storage.BeginAsync(Ct);
        Assert.NotNull(await first.Platform.ClaimJobRunAsync(now, now.AddMinutes(1), Ct));
        // The first claim hasn't committed; a second worker claims meanwhile.
        // It runs in a flow of its own, as a worker does: begun in this one it would be inside the first (SQLite).
        Task<bool> claiming;
        using (ExecutionContext.SuppressFlow())
        {
            claiming = Task.Run(async () =>
            {
                await using var second = await storage.BeginAsync(Ct);
                var claimed = await second.Platform.ClaimJobRunAsync(now, now.AddMinutes(1), Ct);
                await second.CommitAsync(Ct);
                return claimed is not null;
            }, Ct);
        }
        await Task.Delay(300, Ct);
        await first.CommitAsync(Ct);
        Assert.False(await claiming);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.beating' AND state = 'running'"));
    }

    [Fact]
    public async Task A_failed_heartbeat_doesnt_fail_a_run_that_succeeds()
    {
        await using var host = await StartAsync();
        // Every heartbeat (an update of a running run that stays running) fails, as if the database were briefly away.
        await Database.ExecuteAsync(host, TestDb.Either("""
            CREATE FUNCTION aronia.test_fail_beat() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.state = 'running' AND NEW.state = 'running' THEN RAISE EXCEPTION 'heartbeat refused'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER test_fail_beat BEFORE UPDATE ON aronia.job_runs FOR EACH ROW EXECUTE FUNCTION aronia.test_fail_beat();
            """, """
            CREATE TRIGGER test_fail_beat BEFORE UPDATE ON job_runs WHEN OLD.state = 'running' AND NEW.state = 'running'
            BEGIN SELECT RAISE(ABORT, 'heartbeat refused'); END;
            """));
        var queued = (await host.Authoring.PostJson("jobs/test.beating/run")).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.True((bool)run["result"]!["beat"]!);
    }

    [Fact]
    public async Task A_non_ascii_file_name_is_served_by_kestrel_with_an_ascii_fallback_and_its_utf8_name()
    {
        await using var host = await StartAsync(listen: true);
        var upload = (await MediaTests.UploadAsync(host, MediaTests.Jpeg(300, 200), "Fjøsé ved sjøen.png")).Expect(HttpStatusCode.Created).Json["blob"]!;
        // The extension follows the sniffed type, not the name it was uploaded with.
        Assert.Equal("Fjøsé-ved-sjøen.jpg", (string?)upload["name"]);
        var asset = await PublishImageAsync(host, (string)upload["sha256"]!);
        var url = (string)(await host.Query.GetJson($"/api/query/v1/entries/{asset}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;
        foreach (var target in new[] { url, url + "&w=256" })
        {
            using var response = await host.Query.GetAsync(new Uri(target, UriKind.RelativeOrAbsolute), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var disposition = string.Join("", response.Content.Headers.GetValues("Content-Disposition"));
            Assert.True(disposition.All(c => c is >= ' ' and <= '~'), disposition);
            Assert.Contains("filename*=UTF-8''Fj%C3%B8s%C3%A9-ved-sj%C3%B8en.", disposition, StringComparison.Ordinal);
            Assert.Contains("filename=\"Fj_s_-ved-sj_en.", disposition, StringComparison.Ordinal);
        }
        Assert.Equal("inline; filename=\"lake.jpg\"", MediaTypes.ContentDisposition("inline", "lake.jpg"));
        Assert.Equal("logo.jpg", MediaTypes.SafeName("logo.html", "image/jpeg"));
        Assert.Equal("photo.jpeg", MediaTypes.SafeName("photo.jpeg", "image/jpeg"));
        Assert.Equal("notes.txt", MediaTypes.SafeName("notes", "text/plain"));
    }

    [Fact]
    public async Task Unsigned_transforms_are_presets_and_width_buckets_and_never_enlarge_the_source()
    {
        await using var host = await StartAsync();
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 64), "tiny.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var asset = await PublishImageAsync(host, sha);
        var baseUrl = $"/api/query/v1/assets/{asset}/tiny.jpg?v={sha[..12]}";
        static async Task<(int, int)> SizeOf(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var image = NetVips.Image.NewFromBuffer(await response.Content.ReadAsByteArrayAsync(Ct));
            return (image.Width, image.Height);
        }
        Assert.Equal((64, 64), await SizeOf(await host.Query.GetAsync(new Uri($"{baseUrl}&w=3840&dpr=2", UriKind.Relative), Ct)));
        Assert.Equal((64, 64), await SizeOf(await host.Query.GetAsync(new Uri($"{baseUrl}&preset=wide", UriKind.Relative), Ct)));
        foreach (var signedOnly in new[] { "h=640", "w=640&fit=fill", "w=640&q=90", "w=640&fmt=png", "w=640&dpr=3", "w=640&fp=0.5,0.5", "fmt=webp", "preset=card&q=50" })
        {
            (await host.Query.GetJson($"{baseUrl}&{signedOnly}")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        }
        var key = await host.Services.GetRequiredService<AssetServer>().SigningKeyAsync(Ct);
        var query = new Dictionary<string, string> { ["v"] = sha[..12], ["w"] = "3840" };
        Assert.Equal((3840, 3840), await SizeOf(await host.Query.GetAsync(new Uri($"{baseUrl}&w=3840&sig={ImageTransform.Sign(key, Guid.Parse(asset), query)}", UriKind.Relative), Ct)));

        var policy = (await host.Query.GetJson("/api/query/v1/media/policy")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["avif", "webp", "jpeg"], JsonAssert.Strings(policy["formats"]));
        Assert.Equal(2, policy["dpr"]!.AsArray().Count);
        Assert.False((bool)policy["enlarge"]!);
        Assert.Contains("png", JsonAssert.Strings(policy["signed"]!["formats"]));
        Assert.Null(policy["qualities"]);
    }

    [Fact]
    public async Task The_query_openapi_documents_every_query_endpoint_and_uploads_are_multipart()
    {
        await using var host = await StartAsync();
        var query = (await host.Query.GetJson("/api/query/v1/openapi.json")).Expect(HttpStatusCode.OK).Json;
        foreach (var path in new[] { "/assets/{id}/{name}", "/media/policy", "/preview", "/schema", "/health" })
        {
            Assert.NotNull(query["paths"]![path]?["get"]);
        }
        Assert.Equal("binary", (string?)query["components"]!["schemas"]!["File"]!["format"]);
        var authoring = (await host.Authoring.GetJson("openapi.json")).Expect(HttpStatusCode.OK).Json;
        var upload = authoring["paths"]!["/uploads"]!["post"]!["requestBody"]!["content"]!;
        Assert.Null(upload["application/json"]);
        Assert.Equal("binary", (string?)upload["multipart/form-data"]!["schema"]!["properties"]!["file"]!["format"]);
    }

    [Fact]
    public async Task An_upload_without_the_permission_is_refused_before_its_file_is_read()
    {
        await using var host = await StartAsync();
        var created = (await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Reader", ["scopes"] = new JsonArray("content:read") })).Expect(HttpStatusCode.Created).Json;
        using var reader = host.CreateAuthoringClient((string)created["secret"]!);
        using var form = new MultipartFormDataContent();
        // An empty file would be refused as a bad upload, if the file were read first.
        form.Add(new ByteArrayContent([]), "file", "empty.jpg");
        var response = await reader.PostAsync(new Uri("uploads", UriKind.Relative), form, Ct);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("missingScope", (string?)problem["reason"]);
    }

    [Fact]
    public async Task An_image_the_host_cant_read_for_location_data_is_refused_and_a_stripped_one_is_found_by_its_original_hash()
    {
        await using var host = await StartAsync();
        // An HEIC file: this libvips build has no HEVC decoder, so its location data can't be checked or removed.
        byte[] heic = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0, (byte)'m', (byte)'i', (byte)'f', (byte)'1', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 1, 2, 3, 4];
        var refused = (await MediaTests.UploadAsync(host, heic, "IMG_0001.HEIC")).Problem(HttpStatusCode.BadRequest, "usage", "badUpload");
        Assert.Contains("location", (string?)refused["detail"], StringComparison.Ordinal);

        // A JPEG with a location is stored stripped; asking for it by the original file's hash finds the stored blob, so
        // a client (the CLI's $asset) doesn't upload it again.
        var gps = MediaTests.Jpeg(600, 400, gps: true);
        var original = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(gps));
        var stored = (string)(await MediaTests.UploadAsync(host, gps, "gps.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        Assert.NotEqual(original, stored);
        Assert.Equal(stored, (string?)(await host.Authoring.GetJson($"uploads/{original}")).Expect(HttpStatusCode.OK).Json["sha256"]);
        Assert.False(new NetVipsImageProcessor().Probe(Assert.Single(MediaTests.StoredFiles(_blobs, stored))).HasLocation);
    }
}
