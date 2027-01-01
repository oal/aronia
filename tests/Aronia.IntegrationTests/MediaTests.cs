using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.Jobs;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// M6's media: streaming uploads into the file system blob store, asset entries with blobs, asset URLs and presets on
/// the wire, every documented transform rendered with NetVips, the transform policy and signatures, upload safety
/// (sniffing, size and pixel limits, location stripping), and the blob collector.
/// </summary>
public sealed class MediaTests : IDisposable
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

    /// <summary>The files the blob store holds of a blob.</summary>
    private string[] StoredFiles(string sha) => StoredFiles(_blobs, sha);

    internal static string[] StoredFiles(string root, string sha) => Directory.Exists(Path.Combine(root, "blobs", sha[..2], sha[2..4]))
        ? Directory.GetFiles(Path.Combine(root, "blobs", sha[..2], sha[2..4]), sha + "*") : [];

    /// <summary>A JPEG of <paramref name="width"/>×<paramref name="height"/>: a gradient, so crops differ.</summary>
    internal static byte[] Jpeg(int width = 1200, int height = 800, bool gps = false, int? orientation = null)
    {
        using var x = Image.Xyz(width, height);
        using var band = x[0] * (255.0 / width);
        using var other = x[1] * (255.0 / height);
        using var rgb = band.Bandjoin(other, band).Cast(Enums.BandFormat.Uchar);
        if (!gps && orientation is null)
        {
            return rgb.JpegsaveBuffer(q: 85);
        }
        using var tagged = rgb.Mutate(m => Tag(m, gps, orientation));
        return tagged.JpegsaveBuffer(q: 85);
    }

    /// <summary>A PNG of <paramref name="width"/>×<paramref name="height"/> with a gradient, location data and an orientation.</summary>
    internal static byte[] Png(int width, int height, bool gps, int? orientation = null)
    {
        using var x = Image.Xyz(width, height);
        using var band = x[0] * (255.0 / width);
        using var other = x[1] * (255.0 / height);
        using var rgb = band.Bandjoin(other, band).Cast(Enums.BandFormat.Uchar);
        using var tagged = rgb.Mutate(m => Tag(m, gps, orientation));
        return tagged.PngsaveBuffer();
    }

    private static void Tag(MutableImage image, bool gps, int? orientation)
    {
        if (orientation is { } degrees)
        {
            image.Set(GValue.GIntType, "orientation", degrees);
        }
        if (gps)
        {
            image.Set(GValue.GStrType, "exif-ifd3-GPSLatitudeRef", "N");
            image.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "59/1 54/1 0/1");
        }
    }

    private static (int Width, int Height, string Loader) Decode(byte[] bytes)
    {
        using var image = Image.NewFromBuffer(bytes);
        return (image.Width, image.Height, (string)image.Get("vips-loader"));
    }

    internal static async Task<Reply> UploadAsync(AroniaTestHost host, byte[] content, string fileName, string contentType = "image/jpeg")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", fileName);
        var response = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new Reply(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), response);
    }

    private static async Task<(string Asset, string Sha)> PublishedImageAsync(AroniaTestHost host, byte[] jpeg, JsonObject? focalPoint = null)
    {
        var upload = (await UploadAsync(host, jpeg, "Lake view.jpg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["focalPoint"] = focalPoint }, ["alt"] = "A lake at dawn" },
        });
        return (asset, sha);
    }

    private static async Task<(HttpStatusCode Status, byte[] Body, HttpResponseMessage Response)> GetBytesAsync(AroniaTestHost host, string url, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.RelativeOrAbsolute));
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct), response);
    }

    [Fact]
    public async Task An_uploaded_image_becomes_a_published_asset_whose_stub_carries_its_url_dimensions_and_preset_urls()
    {
        await using var host = await StartAsync();
        var jpeg = Jpeg();
        var first = (await UploadAsync(host, jpeg, "Lake view.jpg", "application/octet-stream")).Expect(HttpStatusCode.Created).Json;
        Assert.True((bool)first["created"]!);
        Assert.Equal("image/jpeg", (string?)first["blob"]!["mediaType"]);
        Assert.Equal(1200, (int)first["blob"]!["width"]!);
        Assert.Equal(800, (int)first["blob"]!["height"]!);
        Assert.Equal("Lake-view.jpg", (string?)first["blob"]!["name"]);
        var uploadedAt = (string)first["blob"]!["createdAt"]!;
        Assert.EndsWith("Z", uploadedAt, StringComparison.Ordinal);
        Assert.Null(first["blob"]!["duration"]);
        var sha = (string)first["blob"]!["sha256"]!;
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(jpeg)), sha);
        Assert.False((bool)(await UploadAsync(host, jpeg, "again.jpg")).Expect(HttpStatusCode.Created).Json["created"]!);
        Assert.Single(StoredFiles(sha));
        (await host.Authoring.GetJson($"uploads/{sha}")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"uploads/{new string('0', 64)}")).Problem(HttpStatusCode.NotFound, "not_found", "blob");
        (await host.Authoring.PostJson("uploads", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "badUpload");
        foreach (var type in new[] { "multipart/form-data", "multipart/form-data; boundary", "multipart/form-data; boundary=\"x", "multipart/form-data;;=" })
        {
            using var malformed = new ByteArrayContent([1, 2, 3]);
            malformed.Headers.TryAddWithoutValidation("Content-Type", type);
            var answer = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), malformed, Ct);
            new Reply(answer.StatusCode, JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct)), answer).Problem(HttpStatusCode.BadRequest, "usage", "badUpload");
        }

        var (asset, _) = await PublishedImageAsync(host, jpeg, new JsonObject { ["x"] = 0.25, ["y"] = 0.5 });
        var stored = (await host.Authoring.GetJson($"entries/{asset}")).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!;
        Assert.Equal(1200, (int)stored["width"]!);
        Assert.Equal("Lake-view.jpg", (string?)stored["name"]);
        Assert.Equal(uploadedAt, (string?)stored["createdAt"]);
        Assert.Null(stored["duration"]);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari").Also(a => a["fields"]!["portrait"] = asset));

        var read = (await host.Query.GetJson($"entries/{author}?site=main&select=name,portrait:card:wide")).Expect(HttpStatusCode.OK).Json;
        var stub = read["entry"]?["fields"]?["portrait"] ?? read["fields"]!["portrait"]!;
        var url = (string)stub["url"]!;
        Assert.Equal($"/api/query/v1/assets/{asset}/Lake-view.jpg?v={sha[..12]}", url);
        Assert.Equal("image/jpeg", (string?)stub["mediaType"]);
        Assert.Equal(1200, (int)stub["width"]!);
        Assert.Equal(800, (int)stub["height"]!);
        Assert.Null(stub["duration"]);
        Assert.Equal(uploadedAt, (string?)stub["createdAt"]);
        Assert.Equal("A lake at dawn", (string?)stub["alt"]);
        Assert.False((bool)stub["decorative"]!);
        Assert.Equal(0.25, (double)stub["focalPoint"]!["x"]!);
        Assert.Equal($"{url}&preset=card", (string?)stub["presets"]!["card"]);
        // The asset read whole carries its file's URL in its blob value.
        var whole = (await host.Query.GetJson($"entries/{asset}?site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(url, (string?)(whole["entry"] ?? whole)["fields"]!["blob"]!["url"]);
        Assert.Equal(uploadedAt, (string?)(whole["entry"] ?? whole)["fields"]!["blob"]!["createdAt"]);
        Assert.Null((whole["entry"] ?? whole)["fields"]!["blob"]!["duration"]);

        // The original: the bytes, immutable caching, and the upload safety headers; ranges work.
        var (status, body, response) = await GetBytesAsync(host, url);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(jpeg, body);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(AssetServer.Immutable, response.Headers.CacheControl?.ToString().Replace(" ", "", StringComparison.Ordinal).Replace(",", ", ", StringComparison.Ordinal));
        Assert.Equal("nosniff", string.Join("", response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("sandbox", string.Join("", response.Headers.GetValues("Content-Security-Policy")));
        Assert.Contains($"e:{asset}", string.Join(",", response.Headers.GetValues("Cache-Tag")), StringComparison.Ordinal);
        var range = await GetBytesAsync(host, url, r => r.Headers.Range = new RangeHeaderValue(0, 9));
        Assert.Equal(HttpStatusCode.PartialContent, range.Status);
        Assert.Equal(jpeg[..10], range.Body);

        // The preset renders as WebP at its size, and the second request comes from the transform cache.
        var card = await GetBytesAsync(host, (string)stub["presets"]!["card"]!);
        Assert.Equal(HttpStatusCode.OK, card.Status);
        Assert.Equal("image/webp", card.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((640, 360, "webpload_buffer"), Decode(card.Body));
        Assert.Equal(card.Body, (await GetBytesAsync(host, (string)stub["presets"]!["card"]!)).Body);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache"));

        // A changed file is a new URL; the old one is gone. An unpublished asset isn't served.
        (await host.Query.GetJson(url.Replace(sha[..12], "0123456789ab", StringComparison.Ordinal))).Problem(HttpStatusCode.NotFound, "not_found", "asset");
        (await host.Authoring.PostJson($"entries/{asset}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, (await GetBytesAsync(host, url)).Status);
    }

    [Fact]
    public async Task An_asset_stub_carries_the_blobs_duration_and_upload_time_over_REST_and_GraphQL()
    {
        await using var host = await StartAsync();
        // An MP4 header sniffs as video/mp4; an upload alone doesn't probe a duration.
        byte[] mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        var upload = (await UploadAsync(host, mp4, "Tour.mp4", "application/octet-stream")).Expect(HttpStatusCode.Created).Json["blob"]!;
        Assert.Equal("video/mp4", (string?)upload["mediaType"]);
        Assert.Null(upload["duration"]);
        var uploadedAt = (string)upload["createdAt"]!;
        var sha = (string)upload["sha256"]!;
        // What a media probe records on the blob is copied into the asset's stored blob when it is saved.
        await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET duration = $1 WHERE sha256 = $2", 42.5, sha);
        Assert.Equal(42.5, (double?)(await host.Authoring.GetJson($"uploads/{sha}")).Expect(HttpStatusCode.OK).Json["duration"]);

        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "file",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha } },
        });
        var author = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["attachment"] = asset },
        });

        var stored = (await host.Authoring.GetJson($"entries/{asset}")).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!;
        Assert.Equal((42.5, uploadedAt), ((double?)stored["duration"], (string?)stored["createdAt"]));

        var read = (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK).Json;
        var stub = (read["entry"] ?? read)["fields"]!["attachment"]!;
        Assert.Equal((42.5, uploadedAt), ((double?)stub["duration"], (string?)stub["createdAt"]));
        var whole = (await host.Query.GetJson($"entries/{asset}?site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((42.5, uploadedAt), ((double?)(whole["entry"] ?? whole)["fields"]!["blob"]!["duration"], (string?)(whole["entry"] ?? whole)["fields"]!["blob"]!["createdAt"]));

        var gql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ author: entry(id: "{{author}}", site: "main") { ... on Author { attachment { duration createdAt } } } asset: entry(id: "{{asset}}", site: "main") { ... on File { duration createdAt } } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(gql["errors"]);
        Assert.Equal((42.5, uploadedAt), ((double?)gql["data"]!["author"]!["attachment"]!["duration"], (string?)gql["data"]!["author"]!["attachment"]!["createdAt"]));
        Assert.Equal((42.5, uploadedAt), ((double?)gql["data"]!["asset"]!["duration"], (string?)gql["data"]!["asset"]!["createdAt"]));
    }

    [Fact]
    public async Task An_old_asset_blob_without_upload_time_reads_null_created_at_and_keeps_its_duration()
    {
        await using var host = await StartAsync();
        byte[] mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        var upload = (await UploadAsync(host, mp4, "Old.mp4", "application/octet-stream")).Expect(HttpStatusCode.Created).Json["blob"]!;
        var sha = (string)upload["sha256"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET duration = $1 WHERE sha256 = $2", 42.5, sha);
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "file",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha } },
        });
        var author = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["attachment"] = asset },
        });

        // An asset saved before createdAt was stored has no createdAt in fields.blob.
        var stored = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid", Guid.Parse(asset)))!)!;
        stored["fields"]!["blob"]!.AsObject().Remove("createdAt");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = $1::jsonb WHERE entry_id = $2::uuid", stored.ToJsonString(), Guid.Parse(asset));

        var read = (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK).Json;
        var stub = (read["entry"] ?? read)["fields"]!["attachment"]!;
        Assert.Equal(42.5, (double?)stub["duration"]);
        Assert.Null(stub["createdAt"]);
        var whole = (await host.Query.GetJson($"entries/{asset}?site=main")).Expect(HttpStatusCode.OK).Json;
        var blob = (whole["entry"] ?? whole)["fields"]!["blob"]!;
        Assert.Equal(42.5, (double?)blob["duration"]);
        Assert.Null(blob["createdAt"]);

        var gql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ author: entry(id: "{{author}}", site: "main") { ... on Author { attachment { duration createdAt } } } asset: entry(id: "{{asset}}", site: "main") { ... on File { duration createdAt } } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(gql["errors"]);
        Assert.Equal(42.5, (double?)gql["data"]!["author"]!["attachment"]!["duration"]);
        Assert.Null(gql["data"]!["author"]!["attachment"]!["createdAt"]);
        Assert.Equal(42.5, (double?)gql["data"]!["asset"]!["duration"]);
        Assert.Null(gql["data"]!["asset"]!["createdAt"]);
    }

    [Fact]
    public async Task A_cached_transform_is_marked_used_at_most_once_an_hour()
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, Jpeg());
        var original = $"/api/query/v1/assets/{asset}/Lake-view.jpg?v={sha[..12]}";
        var card = original + "&preset=card";
        async Task GetAsync(string url) => Assert.Equal(HttpStatusCode.OK, (await GetBytesAsync(host, url)).Status);
        async Task<bool> MarkedAsync() => await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE last_used_at > created_at") == 1;
        await GetAsync(card);
        host.Clock.Advance(TimeSpan.FromMinutes(59));
        await GetAsync(card);
        Assert.False(await MarkedAsync());
        if (!SqliteTestStorage.Selected)
        {
            // It asks where the transform is, and nothing else that the original doesn't (counted on Postgres; the core decides it for both storages).
            await GetAsync(original);
            Assert.Equal(1 + await DerivedDraftRouteTests.RoundTripsAsync(host, () => GetAsync(original)), await DerivedDraftRouteTests.RoundTripsAsync(host, () => GetAsync(card)));
        }
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await GetAsync(card);
        Assert.True(await MarkedAsync());
    }

    // Unsigned: a preset or a width bucket, with fmt among the preset's (or avif, webp and jpeg) and dpr up to 2, never larger
    // than the source. Everything else is signed (and may enlarge).
    public static TheoryData<string, int, int, string, bool> Transforms() => new()
    {
        { "w=640", 640, 427, "webpload_buffer", false },
        { "h=384", 576, 384, "webpload_buffer", true },
        { "w=640&h=640", 640, 640, "webpload_buffer", true },
        { "w=640&h=640&fit=cover", 640, 640, "webpload_buffer", true },
        { "w=640&h=640&fit=contain", 640, 640, "webpload_buffer", true },
        { "w=640&h=640&fit=fill", 640, 640, "webpload_buffer", true },
        { "w=640&h=640&fit=inside", 640, 427, "webpload_buffer", true },
        { "w=640&fmt=jpeg", 640, 427, "jpegload_buffer", false },
        { "w=640&fmt=png", 640, 427, "pngload_buffer", true },
        { "w=640&fmt=webp&q=75", 640, 427, "webpload_buffer", true },
        { "w=640&dpr=2", 1280, 853, "webpload_buffer", true },
        { "w=384&dpr=2", 768, 512, "webpload_buffer", false },
        { "w=640&dpr=3", 1920, 1280, "webpload_buffer", true },
        { "w=1920", 1200, 800, "webpload_buffer", false },
        { "w=1920&fmt=webp", 1920, 1280, "webpload_buffer", true },
        { "fmt=webp", 1200, 800, "webpload_buffer", true },
        { "preset=card", 640, 360, "webpload_buffer", false },
        { "preset=card&fmt=jpeg", 640, 360, "jpegload_buffer", false },
        { "preset=card&w=384", 384, 216, "webpload_buffer", false },
        { "preset=card&dpr=2", 1200, 675, "webpload_buffer", false },
        { "preset=card&dpr=2&fmt=webp", 1280, 720, "webpload_buffer", true },
        { "preset=wide", 1200, 800, "webpload_buffer", false },
        { "preset=wide&fmt=webp", 1600, 1067, "webpload_buffer", true },
    };

    [Theory]
    [MemberData(nameof(Transforms))]
    public async Task Every_documented_transform_renders(string query, int width, int height, string loader, bool signed)
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, Jpeg());
        var url = $"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&{query}";
        if (signed)
        {
            var parameters = query.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            parameters["v"] = sha[..12];
            url += "&sig=" + ImageTransform.Sign(await host.Services.GetRequiredService<AssetServer>().SigningKeyAsync(Ct), Guid.Parse(asset), parameters);
        }
        var (status, body, response) = await GetBytesAsync(host, url);
        Assert.True(status == HttpStatusCode.OK, $"{query}: {(int)status} {System.Text.Encoding.UTF8.GetString(body)}");
        Assert.Equal((width, height, loader), Decode(body));
        Assert.Equal(AssetServer.Immutable, response.Headers.CacheControl?.ToString().Replace(" ", "", StringComparison.Ordinal).Replace(",", ", ", StringComparison.Ordinal));
        if (signed && !query.Contains("preset", StringComparison.Ordinal) && query is not ("w=1920&fmt=webp" or "w=640&dpr=2"))
        {
            // Without its signature the same transform is refused.
            (await host.Query.GetJson($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&{query}")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        }
    }

    [Fact]
    public async Task Transforms_outside_the_policy_need_a_signature_and_focal_points_steer_cover_crops()
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, Jpeg(), new JsonObject { ["x"] = 0.0, ["y"] = 0.5 });
        var baseUrl = $"/api/query/v1/assets/{asset}/lake.jpg";
        (await host.Query.GetJson($"{baseUrl}?v={sha[..12]}&w=641")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        (await host.Query.GetJson($"{baseUrl}?w=640&fp=0.9,0.5")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        (await host.Query.GetJson($"{baseUrl}?w=640&zoom=2")).Problem(HttpStatusCode.BadRequest, "usage", "badTransform");
        (await host.Query.GetJson($"{baseUrl}?w=640&fmt=gif")).Problem(HttpStatusCode.BadRequest, "usage", "badTransform");
        (await host.Query.GetJson($"{baseUrl}?preset=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badTransform");

        var key = await host.Services.GetRequiredService<AssetServer>().SigningKeyAsync(Ct);
        var signedQuery = new Dictionary<string, string> { ["v"] = sha[..12], ["w"] = "641", ["h"] = "300", ["fp"] = "1,0.5", ["fit"] = "cover" };
        var sig = ImageTransform.Sign(key, Guid.Parse(asset), signedQuery);
        var signed = await GetBytesAsync(host, $"{baseUrl}?v={sha[..12]}&w=641&h=300&fp=1,0.5&fit=cover&sig={sig}");
        Assert.Equal(HttpStatusCode.OK, signed.Status);
        Assert.Equal((641, 300, "webpload_buffer"), Decode(signed.Body));
        (await host.Query.GetJson($"{baseUrl}?v={sha[..12]}&w=641&h=300&fp=1,0.5&fit=cover&sig={sig}x")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");

        // The stored focal point (the left edge) and fp=1 (the right edge) crop opposite ends of the gradient.
        static double Red(byte[] bytes)
        {
            using var image = Image.NewFromBuffer(bytes);
            return image[0].Avg();
        }
        var leftQuery = new Dictionary<string, string> { ["w"] = "256", ["h"] = "256", ["fit"] = "cover" };
        var left = await GetBytesAsync(host, $"{baseUrl}?w=256&h=256&fit=cover&sig={ImageTransform.Sign(key, Guid.Parse(asset), leftQuery)}");
        var rightQuery = new Dictionary<string, string> { ["w"] = "256", ["h"] = "256", ["fp"] = "1,0.5" };
        var right = await GetBytesAsync(host, $"{baseUrl}?w=256&h=256&fp=1,0.5&sig={ImageTransform.Sign(key, Guid.Parse(asset), rightQuery)}");
        Assert.True(Red(left.Body) < 100, $"the stored focal point keeps the left (dark red) side: {Red(left.Body)}");
        Assert.True(Red(right.Body) > 150, $"fp=1 keeps the right (bright red) side: {Red(right.Body)}");
    }

    [Fact]
    public async Task Uploads_are_sniffed_size_and_pixel_limited_and_lose_their_location()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Media:MaxPixels"] = "500000", ["Aronia:Media:MaxFileBytes"] = "2000" });
        // A text file named .jpg is text, and can't be an image asset's file; it can be a file asset's.
        var text = (await UploadAsync(host, "Just some notes."u8.ToArray(), "photo.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!;
        Assert.Equal("text/plain", (string?)text["mediaType"]);
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = text["sha256"]!.DeepClone() } } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badUpload");
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = new string('a', 64) } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await UploadAsync(host, new byte[3000], "big.bin")).Problem(HttpStatusCode.BadRequest, "usage", "uploadTooLarge");
        (await UploadAsync(host, Jpeg(1200, 800), "huge.jpg")).Problem(HttpStatusCode.BadRequest, "usage", "imageTooLarge");
        (await UploadAsync(host, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3], "broken.jpg")).Problem(HttpStatusCode.BadRequest, "usage", "badUpload");

        var gps = Jpeg(600, 400, gps: true);
        var processor = new NetVipsImageProcessor();
        var original = Path.Combine(_blobs, "gps.jpg");
        await File.WriteAllBytesAsync(original, gps, Ct);
        Assert.True(processor.Probe(original).HasLocation);
        var uploaded = (await UploadAsync(host, gps, "gps.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!;
        var sha = (string)uploaded["sha256"]!;
        Assert.NotEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(gps)), sha);
        Assert.False(processor.Probe(Assert.Single(StoredFiles(sha))).HasLocation);
        Assert.Equal(600, (int)uploaded["width"]!);

        // SVG is stored, never transformed, and served as an attachment.
        var svg = (await UploadAsync(host, "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray(), "logo.svg")).Expect(HttpStatusCode.Created).Json["blob"]!;
        Assert.Equal("image/svg+xml", (string?)svg["mediaType"]);
        var logo = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = svg["sha256"]!.DeepClone() } } });
        var served = await GetBytesAsync(host, $"/api/query/v1/assets/{logo}/logo.svg");
        Assert.StartsWith("attachment", served.Response.Content.Headers.ContentDisposition?.ToString() ?? "", StringComparison.Ordinal);
        Assert.Equal("sandbox", string.Join("", served.Response.Headers.GetValues("Content-Security-Policy")));
        (await host.Query.GetJson($"/api/query/v1/assets/{logo}/logo.svg?w=640")).Problem(HttpStatusCode.BadRequest, "usage", "badTransform");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Large_rotated_jpegs_with_a_location_upload_upright_and_stripped(int orientation)
    {
        await using var host = await StartAsync();
        var jpeg = Jpeg(6000, 4000, gps: true, orientation: orientation);
        var uploaded = (await UploadAsync(host, jpeg, $"photo-{orientation}.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!;
        var (width, height) = orientation is >= 5 and <= 8 ? (4000, 6000) : (6000, 4000);
        Assert.Equal(width, (int)uploaded["width"]!);
        Assert.Equal(height, (int)uploaded["height"]!);
        var stored = Assert.Single(StoredFiles((string)uploaded["sha256"]!));
        var info = new NetVipsImageProcessor().Probe(stored);
        Assert.False(info.HasLocation);
        Assert.Equal((width, height), (info.Width, info.Height));
    }

    [Fact]
    public async Task A_large_rotated_png_with_a_location_uploads_upright_and_stripped()
    {
        await using var host = await StartAsync();
        var png = Png(4000, 3000, gps: true, orientation: 6);
        var uploaded = (await UploadAsync(host, png, "photo.png", "image/png")).Expect(HttpStatusCode.Created).Json["blob"]!;
        Assert.Equal(3000, (int)uploaded["width"]!);
        Assert.Equal(4000, (int)uploaded["height"]!);
        var stored = Assert.Single(StoredFiles((string)uploaded["sha256"]!));
        var info = new NetVipsImageProcessor().Probe(stored);
        Assert.False(info.HasLocation);
        Assert.Equal((3000, 4000), (info.Width, info.Height));
    }

    [Fact]
    public async Task A_rotated_photo_is_turned_upright_when_its_location_is_stripped()
    {
        await using var host = await StartAsync();
        using var black = Image.Black(4000, 3000, bands: 3);
        using var marked = black.Mutate(m => m.DrawRect([255, 0, 0], 0, 0, 240, 240, fill: true));
        using var tagged = marked.Mutate(m => Tag(m, gps: true, orientation: 6));
        var jpeg = tagged.JpegsaveBuffer(q: 95);
        var uploaded = (await UploadAsync(host, jpeg, "turned.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!;
        var stored = File.ReadAllBytes(Assert.Single(StoredFiles((string)uploaded["sha256"]!)));
        using var upright = Image.NewFromBuffer(stored);
        Assert.Equal((3000, 4000), (upright.Width, upright.Height));
        double Red(int x, int y)
        {
            using var patch = upright.Crop(x, y, 24, 24);
            return patch[0].Avg();
        }
        // Orientation 6 turns the raw top-left quarter clockwise into the displayed top-right.
        Assert.True(Red(3000 - 48, 0) > 180, $"the marker is in the top-right corner: {Red(3000 - 48, 0)}");
        Assert.True(Red(0, 0) < 60, $"the top-left corner is black: {Red(0, 0)}");
    }

    [Fact]
    public async Task A_broken_images_error_keeps_libvips_detail_and_no_staging_path()
    {
        var staging = Directory.CreateTempSubdirectory("aronia-staging-").FullName;
        try
        {
            await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Media:StagingDirectory"] = staging });
            var refused = (await UploadAsync(host, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3], "broken.jpg")).Problem(HttpStatusCode.BadRequest, "usage", "badUpload");
            var detail = (string)refused["detail"]!;
            Assert.Contains("premature end of JPEG image", detail, StringComparison.Ordinal);
            Assert.Contains(": ", detail, StringComparison.Ordinal);
            Assert.DoesNotContain(staging, detail, StringComparison.Ordinal);
            Assert.DoesNotContain(".upload", detail, StringComparison.Ordinal);

            // A loader error that names the file shows "the file" in place of the staged path.
            var processor = new NetVipsImageProcessor();
            var junk = Path.Combine(staging, "unknown.upload");
            File.WriteAllText(junk, "not an image");
            var invalid = Assert.Throws<InvalidImageException>(() => processor.Probe(junk));
            Assert.Contains("not a known file format", invalid.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("the file", invalid.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(staging, invalid.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("unknown.upload", invalid.Message, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Theory]
    // libvips' error buffer is the process's: a line about another file handled at the same moment can be in it.
    [InlineData("VipsForeignLoad: \"/tmp/aronia-uploads/0123.upload\" is not a known file format\nVipsJpeg: premature end of JPEG image\n", "VipsJpeg: premature end of JPEG image")]
    [InlineData("VipsForeignLoad: \"/srv/up loads/mine.upload\" is not a known file format\n", "VipsForeignLoad: \"the file\" is not a known file format")]
    [InlineData("VipsForeignLoad: \"/srv/up loads/mine.upload.clean\" is bad\n", "VipsForeignLoad: \"the file\" is bad")]
    [InlineData("unable to open /srv/blobs/ab/cd\n\n", "the file can't be read as an image")]
    [InlineData("C:\\Temp\\0123.upload: bad header\nwebp: image/webp 3/4 rows", "webp: image/webp 3/4 rows")]
    [InlineData("VipsForeignLoad: \"data/staging/0123.upload\" is not a known file format\nVipsJpeg: bad", "VipsJpeg: bad")]
    [InlineData("0123.upload.clean: bad header", "the file can't be read as an image")]
    [InlineData("", "the file can't be read as an image")]
    public void An_images_error_names_no_other_file(string error, string expected) =>
        Assert.Equal(expected, NetVipsImageProcessor.Message(error, "/srv/up loads/mine.upload", "/srv/up loads/mine.upload.clean"));

    [Fact]
    public void A_relative_staging_folder_is_used_by_its_full_path() =>
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "data", "staging"), new MediaOptions { StagingDirectory = Path.Combine("data", "staging") }.Staging);

    [Fact]
    public async Task The_blob_collector_removes_unreferenced_blobs_after_the_grace_period_and_only_by_allow_destructive()
    {
        await using var host = await StartAsync();
        var (asset, used) = await PublishedImageAsync(host, Jpeg(400, 300));
        var orphan = (string)(await UploadAsync(host, Jpeg(300, 200), "orphan.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        Assert.Equal(HttpStatusCode.OK, (await GetBytesAsync(host, $"/api/query/v1/assets/{asset}/x.jpg?w=256")).Status);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        (await host.Authoring.PostJson("jobs/blobs.collect/run")).Problem(HttpStatusCode.Forbidden, "refused", "destructiveNotAllowed");

        // Within the grace period nothing goes.
        (await host.Authoring.PostJson("jobs/blobs.collect/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.blobs"));

        host.Clock.Advance(TimeSpan.FromDays(2));
        var run = (await host.Authoring.PostJson("jobs/blobs.collect/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted).Json;
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(1, (int)(await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["blobs"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.blobs WHERE sha256 = $1", orphan));
        Assert.Empty(StoredFiles(orphan));
        Assert.Single(StoredFiles(used));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache"));
    }

    [Fact]
    public async Task A_plan_upserts_the_asset_of_an_uploaded_blob_with_asset_and_references_it()
    {
        await using var host = await StartAsync();
        var sha = (string)(await UploadAsync(host, Jpeg(800, 600), "kari.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c", ["publish"] = true,
                ["steps"] = new JsonArray(new JsonObject
                {
                    ["create"] = "author", ["key"] = "kari",
                    ["fields"] = new JsonObject
                    {
                        ["name"] = "Kari",
                        ["portrait"] = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" }, ["alt"] = "Kari by the sea" },
                    },
                }),
            },
        };
        var applied = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        var author = (string)applied["steps"]![0]!["entry"]!;
        var read = (await host.Query.GetJson($"entries/{author}?site=main&select=name,portrait:card")).Expect(HttpStatusCode.OK).Json;
        var stub = (read["entry"] ?? read)["fields"]!["portrait"]!;
        Assert.Equal("image", (string?)stub["type"]);
        Assert.Equal("Kari by the sea", (string?)stub["alt"]);
        Assert.EndsWith($"/kari.jpg?v={sha[..12]}", (string?)stub["url"], StringComparison.Ordinal);
        Assert.Equal(800, (int)stub["width"]!);
        // Applying it again changes nothing.
        Assert.Null((await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json["changeset"]);
        // A file path is the CLI's to upload; the API refuses it.
        plan["plan"]!["steps"]![0]!["fields"]!["portrait"]!["$asset"] = "@files/kari.jpg";
        (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    [Fact]
    public async Task An_asset_value_of_a_plan_is_compared_with_what_its_changeset_shows()
    {
        await using var host = await StartAsync();
        var sha = (string)(await UploadAsync(host, Jpeg(800, 600), "kari.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        const string Id = "0197a000-0000-7000-8000-00000000a001";
        JsonObject Plan(string? changeset, string name) => new()
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["changeset"] = changeset is null ? null : new JsonObject { ["id"] = changeset, ["title"] = "Portraits" },
                ["steps"] = new JsonArray(new JsonObject
                {
                    ["create"] = "author", ["id"] = Id,
                    ["fields"] = new JsonObject
                    {
                        ["name"] = name,
                        ["portrait"] = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" }, ["alt"] = "Kari by the sea" },
                    },
                }),
            },
        };
        var first = (await host.Authoring.PostJson("plans/apply", Plan(null, "Kari"))).Expect(HttpStatusCode.OK).Json;
        (await host.Authoring.PostJson($"changesets/{first["changeset"]}/publish")).Expect(HttpStatusCode.OK);
        var portrait = (string)(await Cs.EntryAsync(host, Id))["fields"]!["portrait"]!["id"]!;
        // Both taken down, with drafts of their own in the shared layer.
        foreach (var (entry, set) in new[] { (Id, new JsonObject { ["name"] = "Kari N." }), (portrait, new JsonObject { ["alt"] = "Shared" }) })
        {
            (await host.Authoring.PostConfirmed($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, entry, null, set)).Expect(HttpStatusCode.OK);
        }

        // As last published, so a changeset shows the plan's values already.
        Assert.Null((await host.Authoring.PostJson("plans/apply", Plan(null, "Kari"))).Expect(HttpStatusCode.OK).Json["changeset"]);
        var changed = (await host.Authoring.PostJson("plans/apply", Plan(null, "Kari M."))).Expect(HttpStatusCode.OK).Json;
        var changeset = (string)changed["changeset"]!;
        Assert.Equal("Kari M.", (string?)(await Cs.EntryAsync(host, Id, changeset))["fields"]!["name"]);
        Assert.Equal("Kari by the sea", (string?)(await Cs.EntryAsync(host, portrait, changeset))["fields"]!["alt"]);
        Assert.Equal("unchanged", (string?)(await host.Authoring.PostJson("plans/apply", Plan(changeset, "Kari M."))).Expect(HttpStatusCode.OK).Json["steps"]![0]!["outcome"]);
    }

    [Fact]
    public async Task GraphQL_resolves_references_declared_with_an_interface_as_REST_does()
    {
        await using var host = await StartAsync();
        var (asset, sha) = await PublishedImageAsync(host, Jpeg());
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari").Also(a => a["fields"]!["portrait"] = asset));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("en", "Docs", author, locale: "en"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("hello", "Hello", author, parent: root, locale: "en",
            extra: new JsonObject { ["related"] = root }));
        var gql = new GraphQL.GraphQLHarness(host);

        // Ref<IPage> is the interface Page (its shared fields, and per-type fragments); Asset<IImage> the interface IImage.
        var body = await gql.RunAsync($$"""
            {
              entry(id: "{{article}}", site: "docs") {
                ... on Article {
                  heading
                  related { __typename id ... on Page { slug } ... on Article { heading } }
                  author { name portrait { __typename ... on IImage { url width alt decorative } ... on Image { height } } }
                }
              }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var entry = body["data"]!["entry"]!;
        Assert.Equal("Article", (string?)entry["related"]!["__typename"]);
        Assert.Equal("en", (string?)entry["related"]!["slug"]);
        Assert.Equal("Docs", (string?)entry["related"]!["heading"]);
        var portrait = entry["author"]!["portrait"]!;
        Assert.Equal("Image", (string?)portrait["__typename"]);
        Assert.Equal($"/api/query/v1/assets/{asset}/Lake-view.jpg?v={sha[..12]}", (string?)portrait["url"]);
        Assert.Equal(1200, (int)portrait["width"]!);
        Assert.Equal(800, (int)portrait["height"]!);
        Assert.Equal("A lake at dawn", (string?)portrait["alt"]);
        Assert.False((bool)portrait["decorative"]!);

        // The same as REST's select, and the same cache tags.
        var rest = (await host.Query.GetJson($"entries/{article}?site=docs&select=heading,related{{slug,heading}},author{{name,portrait}}")).Expect(HttpStatusCode.OK).Json;
        var restEntry = rest["entry"] ?? rest;
        Assert.Equal((string?)restEntry["fields"]!["related"]!["fields"]!["slug"], (string?)entry["related"]!["slug"]);
        Assert.Equal((string?)restEntry["fields"]!["author"]!["fields"]!["portrait"]!["url"], (string?)portrait["url"]);
        Assert.Equal(rest["meta"]!["cacheTags"]!.AsArray().Select(t => (string?)t).Order(), body["extensions"]!["cacheTags"]!.AsArray().Select(t => (string?)t).Order());
    }
}
