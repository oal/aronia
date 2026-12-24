using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.Jobs;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// AVIF and image safety (M10-A, docs/spec/10-platform.md#media): <c>fmt=avif</c> renders through NetVips (libheif with
/// aom), unsigned within the policy; the AVIF budget gives WebP (no-store, <c>Aronia-Transform-Fallback</c>) when it is
/// full and queues the AVIF, which <c>transforms.avif</c> generates; the job also generates each AVIF preset of published
/// images; and the decompression-bomb checks refuse images by what their header declares (pixels, a side, frames, their
/// pixels together, decoded memory) quickly, at upload and before every render.
/// </summary>
public sealed class MediaAvifTests : IDisposable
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

    private Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
            configuration: configuration);

    private static async Task<(string Asset, string Sha)> PublishedImageAsync(AroniaTestHost host, byte[] bytes, string name = "lake.jpg", string type = "image/jpeg")
    {
        var upload = (await MediaTests.UploadAsync(host, bytes, name, type)).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        return (asset, sha);
    }

    private static async Task<(HttpStatusCode Status, byte[] Body, HttpResponseMessage Response)> GetBytesAsync(AroniaTestHost host, string url)
    {
        var response = await host.Query.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute), Ct);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct), response);
    }

    private static (int Width, int Height, string Loader) Decode(byte[] bytes)
    {
        using var image = Image.NewFromBuffer(bytes);
        return (image.Width, image.Height, (string)image.Get("vips-loader"));
    }

    [Fact]
    public async Task AVIF_renders_unsigned_within_the_policy_and_an_AVIF_upload_is_read()
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, MediaTests.Jpeg(1200, 800));
        var (status, body, response) = await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&w=640&fmt=avif");
        Assert.True(status == HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(body));
        Assert.Equal("image/avif", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((640, 427, "heifload_buffer"), Decode(body));
        Assert.True(response.Headers.CacheControl!.Public);
        Assert.False(response.Headers.Contains("Aronia-Transform-Fallback"));
        Assert.EndsWith(".avif\"", response.Content.Headers.ContentDisposition!.ToString().Split(';').First(p => p.Contains("filename=", StringComparison.Ordinal)), StringComparison.Ordinal);
        // A preset lists the formats it may be asked for unsigned: wide lists avif, card doesn't.
        Assert.Equal(HttpStatusCode.OK, (await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?preset=wide&w=640&fmt=avif")).Status);
        (await host.Query.GetJson($"/api/query/v1/assets/{asset}/lake.jpg?preset=card&fmt=avif")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        var policy = (await host.Query.GetJson("media/policy")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("avif", policy["formats"]!.AsArray().Select(f => (string?)f));

        // An AVIF upload is probed (dimensions) and rendered.
        using var source = Image.Black(320, 200, bands: 3) + 128;
        var avif = source.Cast(Enums.BandFormat.Uchar).HeifsaveBuffer(compression: Enums.ForeignHeifCompression.Av1, q: 50);
        var (uploaded, uploadedSha) = await PublishedImageAsync(host, avif, "photo.avif", "image/avif");
        Assert.Equal(320, await Database.ScalarAsync(host, "SELECT width FROM aronia.blobs WHERE sha256 = $1", uploadedSha));
        var webp = await GetBytesAsync(host, $"/api/query/v1/assets/{uploaded}/photo.avif?w=256");
        Assert.Equal((256, 160, "webpload_buffer"), Decode(webp.Body));
    }

    [Fact]
    public async Task A_full_AVIF_budget_serves_WebP_that_no_cache_keeps_and_the_job_generates_the_AVIF()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Media:MaxConcurrentAvifEncodes"] = "1" });
        var (asset, sha) = await PublishedImageAsync(host, MediaTests.Jpeg(800, 600));
        var url = $"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&w=384&fmt=avif";
        var budget = host.Services.GetRequiredService<AvifBudget>();
        Assert.True(budget.TryEnter());
        try
        {
            // Every slot taken: WebP now, not kept by any cache, and the AVIF queued once however often it is asked for.
            for (var i = 0; i < 2; i++)
            {
                var (status, body, response) = await GetBytesAsync(host, url);
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal((384, 288, "webpload_buffer"), Decode(body));
                Assert.True(response.Headers.CacheControl!.NoStore);
                Assert.Equal("webp", response.Headers.GetValues("Aronia-Transform-Fallback").Single());
            }
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_queue WHERE blob_sha256 = $1", sha));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'transforms.avif' AND state = 'queued'"));
        }
        finally
        {
            budget.Exit();
        }
        // The job renders it (waiting for a slot like any encode), and the URL serves AVIF from then on, cached for a year.
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_queue"));
        // The fallback's render, and (the same run) the wide preset's AVIF renders: the preset and the buckets up to 800 pixels.
        Assert.Equal(1 + 7, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1 AND media_type = 'image/avif'", sha));
        var (_, avif, served) = await GetBytesAsync(host, url);
        Assert.Equal("image/avif", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal((384, 288, "heifload_buffer"), Decode(avif));
        Assert.Equal(AssetServer.Immutable, served.Headers.CacheControl!.ToString().Replace(" ", "", StringComparison.Ordinal).Replace(",", ", ", StringComparison.Ordinal));
        Assert.False(served.Headers.Contains("Aronia-Transform-Fallback"));
        // The budget is whole again.
        Assert.Equal(1, budget.Available);
    }

    [Fact]
    public async Task The_job_generates_each_AVIF_preset_of_published_images()
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, MediaTests.Jpeg(300, 200));
        var run = (await host.Authoring.PostJson("jobs/transforms.avif/run")).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var result = (await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!;
        // wide (avif among its formats): the preset itself and each width bucket up to the image's 300 pixels (64, 128, 256).
        Assert.Equal(4, (int)result["queued"]!);
        Assert.Equal(4, (int)result["rendered"]!);
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1 AND media_type = 'image/avif'", sha));
        // Those are what the URLs <Image> builds ask for: served from the cache.
        var cached = await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?preset=wide&w=128&fmt=avif");
        Assert.Equal("image/avif", cached.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
        // Again: nothing left to do.
        var again = (await host.Authoring.PostJson("jobs/transforms.avif/run")).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(0, (int)(await host.Authoring.GetJson($"jobs/runs/{again["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["queued"]!);
    }

    [Fact]
    public async Task The_job_generates_a_height_only_presets_buckets_up_to_the_width_the_images_shape_gives_it()
    {
        await using var first = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        await using var host = await RunningHostTests.Versioned.StartAsync(first, "strip", manifest => manifest["presets"] = new JsonArray(
            new JsonObject { ["name"] = "strip", ["height"] = 200, ["fit"] = "cover", ["formats"] = new JsonArray("avif", "webp") }));
        var (asset, _) = await PublishedImageAsync(host, MediaTests.Jpeg(1200, 800));
        await host.Authoring.PostJson("jobs/transforms.avif/run");
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        // 200 pixels high is 300 wide: the preset itself, 64, 128 and 256, all in the image's shape.
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
        foreach (var (query, width, height) in new[] { ("", 300, 200), ("&w=256", 256, 171), ("&w=64", 64, 43) })
        {
            var (status, body, _) = await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?preset=strip{query}&fmt=avif");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal((width, height, "heifload_buffer"), Decode(body));
        }
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
    }

    [Fact]
    public async Task The_job_generates_the_smallest_bucket_for_a_preset_narrower_than_every_bucket()
    {
        await using var first = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        await using var host = await RunningHostTests.Versioned.StartAsync(first, "strip", manifest => manifest["presets"] = new JsonArray(
            new JsonObject { ["name"] = "strip", ["height"] = 80, ["fit"] = "cover", ["formats"] = new JsonArray("avif", "webp") }));
        var (asset, _) = await PublishedImageAsync(host, MediaTests.Jpeg(600, 800));
        await host.Authoring.PostJson("jobs/transforms.avif/run");
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        // 80 pixels high is 60 wide, below the smallest bucket (64), which is what <Image> then asks for.
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
        var (status, body, _) = await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?preset=strip&w=64&fmt=avif");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((64, 85, "heifload_buffer"), Decode(body));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
    }

    [Fact]
    public async Task The_job_generates_the_buckets_an_images_srcset_asks_for_in_each_fit()
    {
        await using var first = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        await using var host = await RunningHostTests.Versioned.StartAsync(first, "fits", manifest => manifest["presets"] = new JsonArray(
            new JsonObject { ["name"] = "frame", ["width"] = 256, ["height"] = 256, ["fit"] = "inside", ["formats"] = new JsonArray("avif") },
            new JsonObject { ["name"] = "tall", ["width"] = 256, ["height"] = 1600, ["fit"] = "cover", ["formats"] = new JsonArray("avif") },
            new JsonObject { ["name"] = "logo", ["width"] = 256, ["height"] = 64, ["fit"] = "contain", ["formats"] = new JsonArray("avif") }));
        var (asset, _) = await PublishedImageAsync(host, MediaTests.Jpeg(100, 200));
        await host.Authoring.PostJson("jobs/transforms.avif/run");
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        // inside: 100x200, and every bucket up to the one that renders it whole. cover: 32x200, and the smallest bucket.
        // contain: 256x64, padded wider than the image, and every bucket up to it.
        (string Query, int Width, int Height)[] renders = [("frame", 100, 200), ("frame&w=64", 32, 64), ("frame&w=128", 64, 128), ("frame&w=256", 100, 200), ("tall", 32, 200), ("tall&w=64", 32, 200),
            ("logo", 256, 64), ("logo&w=64", 64, 16), ("logo&w=128", 128, 32), ("logo&w=256", 256, 64)];
        // The inside and contain presets are the same renders as their widest buckets.
        Assert.Equal(renders.Length - 2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
        foreach (var (query, width, height) in renders)
        {
            var (status, body, _) = await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/lake.jpg?preset={query}&fmt=avif");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal((width, height, "heifload_buffer"), Decode(body));
        }
        Assert.Equal(renders.Length - 2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE media_type = 'image/avif'"));
    }

    /// <summary>A PNG whose header declares <paramref name="width"/>×<paramref name="height"/> and holds no pixel data: a few dozen bytes.</summary>
    private static byte[] DeclaredPng(int width, int height)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            var chunk = new byte[12 + data.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            typeBytes.CopyTo(chunk, 4);
            data.CopyTo(chunk, 8);
            var crc = Crc32([.. typeBytes, .. data]);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), crc);
            return chunk;
        }
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 2; // RGB
        // An IDAT holding one empty deflate block (the image's data, cut short).
        return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", header), .. Chunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]), .. Chunk("IEND", [])];
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    /// <summary>An animated GIF of <paramref name="frames"/> frames of <paramref name="side"/>×<paramref name="side"/>.</summary>
    private static byte[] AnimatedGif(int frames, int side)
    {
        // Each frame differs from the last (the GIF encoder merges identical frames).
        using var xyz = Image.Xyz(side, side * frames);
        using var gray = (xyz[1] / side * 37 % 256).Cast(Enums.BandFormat.Uchar);
        using var paged = gray.Mutate(m => m.Set(GValue.GIntType, "page-height", side));
        return paged.GifsaveBuffer();
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task Decompression_bombs_are_refused_from_their_header_quickly()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Media:MaxFrames"] = "100",
            ["Aronia:Media:MaxTotalPixels"] = "3000000",
            ["Aronia:Media:MaxDecodedBytes"] = "10000000",
        });
        var processor = new NetVipsImageProcessor();
        var cases = new List<(string Name, byte[] Bytes, string Type, string Why)>
        {
            // Huge dimensions in a tiny file: refused by the pixel limit before any decoding.
            ("declared.png", DeclaredPng(100_000, 100_000), "image/png", "megapixels"),
            // A thin image under the pixel limit with a side past the longest allowed.
            ("thin.png", (Image.Black(40_000, 1) + 0).Cast(Enums.BandFormat.Uchar).PngsaveBuffer(), "image/png", "longer than"),
            // Many frames, and frames whose pixels add up.
            ("frames.gif", AnimatedGif(150, 2), "image/gif", "frames, more than"),
            ("pixels.gif", AnimatedGif(90, 200), "image/gif", "together"),
            // Sixteen bits per sample: twice the memory of the same pixels in eight.
            ("deep.png", (Image.Black(1500, 1500, bands: 4) + 1).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16).PngsaveBuffer(), "image/png", "decoded"),
        };
        foreach (var (name, bytes, type, why) in cases)
        {
            var started = Stopwatch.GetTimestamp();
            var reply = await MediaTests.UploadAsync(host, bytes, name, type);
            var elapsed = Stopwatch.GetElapsedTime(started);
            Assert.True(reply.Status == HttpStatusCode.BadRequest && (string?)reply.Json?["reason"] == "imageTooLarge", $"{name}: {(int)reply.Status} {reply.Json?.ToJsonString()}");
            Assert.Contains(why, (string?)reply.Json!["detail"], StringComparison.Ordinal);
            Assert.True(elapsed < TimeSpan.FromSeconds(3), $"{name} took {elapsed}");
        }
        // The header is all the checks read: a declared frame count comes from it.
        var gif = Path.Combine(_blobs, "frames.gif");
        await File.WriteAllBytesAsync(gif, AnimatedGif(150, 2), Ct);
        Assert.Equal(150, processor.Probe(gif).Frames);
        // Under the limits, an animated image is fine (its first frame renders), as is an 8-bit image of the same size.
        (await MediaTests.UploadAsync(host, AnimatedGif(3, 40), "small.gif", "image/gif")).Expect(HttpStatusCode.Created);
        (await MediaTests.UploadAsync(host, (Image.Black(1500, 1500, bands: 4) + 1).Cast(Enums.BandFormat.Uchar).PngsaveBuffer(), "shallow.png", "image/png"))
            .Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Every_render_checks_the_limits_again()
    {
        await using var host = await StartAsync();
        var (asset, _) = await PublishedImageAsync(host, MediaTests.Jpeg(600, 400));
        // A lower limit after the upload: the render reads the header again and refuses it.
        host.Services.GetRequiredService<MediaOptions>().MaxInputSide = 500;
        (await host.Query.GetJson($"/api/query/v1/assets/{asset}/lake.jpg?w=256")).Problem(HttpStatusCode.BadRequest, "usage", "imageTooLarge");
    }
}
