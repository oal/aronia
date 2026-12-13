using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Restricted files (M20-C, docs/spec/09-security.md#visibility-m20): a restricted asset's file, and every transform of it,
/// is served only on a URL the engine signed in an answer to a reader who sees the asset. The URL stays the same within an
/// hour and works until the end of the next one; its plain URL is refused; public assets are as they were.
/// </summary>
public sealed class RestrictedFileTests : IDisposable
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

    private Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    /// <summary>A small PDF, an author's attachment (a built-in file asset).</summary>
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n");

    private static Action<HttpRequestMessage> As(string token, string? visitor = null) => r =>
    {
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (visitor is not null)
        {
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", visitor);
        }
    };

    private static async Task<string> ReadTokenAsync(AroniaTestHost host, params string[] groups) =>
        (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "main", ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)g)]),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

    /// <summary>A published asset of <paramref name="bytes"/>, made members-only when asked, and a published author showing it.</summary>
    private static async Task<(string Asset, string Author, string Sha)> PublishedAsync(AroniaTestHost host, byte[] bytes, string name, string mediaType, bool membersOnly)
    {
        var sha = (string)(await MediaTests.UploadAsync(host, bytes, name, mediaType)).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = Image(mediaType) ? "image" : "file",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, [Image(mediaType) ? "alt" : "title"] = name },
        });
        if (membersOnly)
        {
            (await host.Authoring.PostJson($"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        }
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author($"Author of {name}").Also(a => a["fields"]![Image(mediaType) ? "portrait" : "attachment"] = asset));
        return (asset, author, sha);
    }

    private static bool Image(string mediaType) => mediaType.StartsWith("image/", StringComparison.Ordinal);

    private static async Task<(HttpStatusCode Status, byte[] Body, HttpResponseMessage Response)> GetAsync(AroniaTestHost host, string url)
    {
        var response = await host.Query.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute), Ct);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct), response);
    }

    private static string Plain(string url) => url[..url.IndexOf("&access=", StringComparison.Ordinal)];

    private static DateTimeOffset ExpiryOf(string url)
    {
        var access = url[(url.IndexOf("&access=", StringComparison.Ordinal) + "&access=".Length)..];
        return DateTimeOffset.FromUnixTimeSeconds(long.Parse(access.Split('~', '&')[0], CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_members_only_pdf_is_served_on_a_member_s_signed_url_for_two_hours_at_most_and_never_on_its_plain_url()
    {
        await using var host = await StartAsync();
        var (asset, author, sha) = await PublishedAsync(host, Pdf, "Annual report.pdf", "application/pdf", membersOnly: true);
        var token = await ReadTokenAsync(host, "members", "staff");

        // An anonymous reader, and a visitor who isn't signed in: no URL at all (the reference is null, the asset restricted).
        foreach (var reader in new Action<HttpRequestMessage>?[] { null, As(token, "public"), As(token, "staff") })
        {
            var read = (await host.Query.GetJson($"entries/{author}?site=main", reader)).Expect(HttpStatusCode.OK);
            Assert.Null(read.Json["fields"]!["attachment"]);
            Assert.DoesNotContain("access=", read.Json.ToJsonString(), StringComparison.Ordinal);
        }
        (await host.Query.GetJson($"entries/{asset}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");

        // A member's read: the stub's URL is signed, and so is the asset's own read whole.
        var member = (await host.Query.GetJson($"entries/{author}?site=main", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.True(member.Response.Headers.CacheControl!.Private);
        var url = (string)member.Json["fields"]!["attachment"]!["url"]!;
        Assert.Contains($"/api/query/v1/assets/{asset}/", url, StringComparison.Ordinal);
        Assert.Contains($"v={sha[..12]}&access=", url, StringComparison.Ordinal);
        var whole = (await host.Query.GetJson($"entries/{asset}?site=main", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Equal(url, (string?)whole.Json["fields"]!["blob"]!["url"]);

        // The same within the hour, in a batch too: the expiry is the end of the next hour.
        var now = host.Clock.GetUtcNow();
        var expires = ExpiryOf(url);
        Assert.True(expires > now + TimeSpan.FromHours(1) && expires <= now + TimeSpan.FromHours(2), $"{now:O} → {expires:O}");
        Assert.Equal(0, expires.ToUnixTimeSeconds() % 3600);
        var batch = (await host.Query.PostJson("batch", new JsonObject { ["a"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["id"] = author } } }, As(token, "members")))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(url, (string?)batch.Json["a"]!["fields"]!["attachment"]!["url"]);

        // The authoring reader sees every asset: its stub is signed too.
        var authoring = (await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK);
        Assert.Contains("&access=", (string?)authoring.Json["fields"]!["attachment"]!["url"], StringComparison.Ordinal);

        // The file, privately, until the URL expires; its plain URL is refused whoever asks.
        var file = await GetAsync(host, url);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        Assert.Equal(Pdf, file.Body);
        Assert.True(file.Response.Headers.CacheControl!.Private);
        Assert.InRange(file.Response.Headers.CacheControl.MaxAge!.Value, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        Assert.Equal("sandbox", file.Response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("attachment", file.Response.Content.Headers.ContentDisposition!.DispositionType);
        (await host.Query.GetJson(Plain(url))).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        (await host.Query.GetJson(Plain(url), As(token, "members"))).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");

        // Tampered with, moved to another asset, or with its expiry pushed out: refused.
        (await host.Query.GetJson(url[..^1] + (url[^1] == 'A' ? 'B' : 'A'))).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        var access = url[(url.IndexOf("&access=", StringComparison.Ordinal) + 1)..];
        var (other, _, _) = await PublishedAsync(host, Pdf.Concat("% other\n"u8.ToArray()).ToArray(), "Other.pdf", "application/pdf", membersOnly: true);
        (await host.Query.GetJson($"assets/{other}/Other.pdf?{access}")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        var later = access.Replace(expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), (expires.ToUnixTimeSeconds() + 3600).ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
        (await host.Query.GetJson($"assets/{asset}/x.pdf?{later}")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");

        // Into the next hour it still works and a new read gives a new URL; a second before it expires it works, after it
        // doesn't, while a read then gives one that does.
        host.Clock.Advance(expires - now - TimeSpan.FromMinutes(59));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, url)).Status);
        var next = (string)(await host.Query.GetJson($"entries/{author}?site=main", As(token, "members"))).Expect(HttpStatusCode.OK).Json["fields"]!["attachment"]!["url"]!;
        Assert.NotEqual(url, next);
        Assert.Equal(expires + TimeSpan.FromHours(1), ExpiryOf(next));
        host.Clock.Advance(TimeSpan.FromMinutes(59) - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, url)).Status);
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        (await host.Query.GetJson(url)).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, next)).Status);

        // Made public again, its plain URL serves it as any public file; an old signed URL is still the same file.
        (await host.Authoring.PostConfirmed($"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") })).Expect(HttpStatusCode.OK);
        var plain = await GetAsync(host, Plain(next));
        Assert.Equal(HttpStatusCode.OK, plain.Status);
        Assert.Equal(AssetServer.Immutable, plain.Response.Headers.CacheControl!.ToString());
        Assert.DoesNotContain("access=", (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_transform_of_a_restricted_image_needs_the_signature_and_keeps_it_as_the_helpers_append()
    {
        await using var host = await StartAsync();
        var (asset, author, _) = await PublishedAsync(host, MediaTests.Jpeg(1200, 800), "Members lake.jpg", "image/jpeg", membersOnly: true);
        var token = await ReadTokenAsync(host, "members");

        var stub = (await host.Query.GetJson($"entries/{author}?site=main&select=name,portrait:card:wide", As(token, "members"))).Expect(HttpStatusCode.OK).Json["fields"]!["portrait"]!;
        var url = (string)stub["url"]!;
        Assert.Contains("&access=", url, StringComparison.Ordinal);
        Assert.Equal($"{url}&preset=card", (string?)stub["presets"]!["card"]);

        // Presets, width buckets in every format (AVIF included), and a transform signed on the server (its sig covers the
        // transform; access the file): all served privately with the signature, none without it.
        var key = await host.Services.GetRequiredService<AssetServer>().SigningKeyAsync(Ct);
        var query = new Dictionary<string, string> { ["v"] = url.Split("v=")[1][..12], ["h"] = "100", ["fit"] = "cover" };
        var sig = ImageTransform.Sign(key, Guid.Parse(asset), query);
        foreach (var transform in new[] { "&preset=card", "&preset=wide&fmt=avif", "&w=256&fmt=webp", "&w=256&fmt=jpeg", "&w=256&fmt=avif", "&w=256&fmt=webp&dpr=2", $"&h=100&fit=cover&sig={sig}" })
        {
            var signed = await GetAsync(host, url + transform);
            Assert.True(signed.Status == HttpStatusCode.OK, $"{transform}: {signed.Status} {Encoding.UTF8.GetString(signed.Body)}");
            Assert.StartsWith("image/", signed.Response.Content.Headers.ContentType!.MediaType, StringComparison.Ordinal);
            Assert.True(signed.Response.Headers.CacheControl is { Private: true } or { NoStore: true }, $"{transform}: {signed.Response.Headers.CacheControl}");
            Assert.False(signed.Response.Headers.CacheControl!.Public);
            (await host.Query.GetJson(Plain(url) + transform)).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        }
        // The signature still doesn't widen the transform policy.
        (await host.Query.GetJson(url + "&h=100")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
    }

    [Fact]
    public async Task A_public_asset_keeps_its_plain_url_and_caching_for_every_reader()
    {
        await using var host = await StartAsync();
        var (_, author, sha) = await PublishedAsync(host, MediaTests.Jpeg(640, 480), "Public lake.jpg", "image/jpeg", membersOnly: false);
        var token = await ReadTokenAsync(host, "members");
        foreach (var reader in new Action<HttpRequestMessage>?[] { null, As(token), As(token, "members") })
        {
            var stub = (await host.Query.GetJson($"entries/{author}?site=main&select=portrait:card", reader)).Expect(HttpStatusCode.OK).Json["fields"]!["portrait"]!;
            var url = (string)stub["url"]!;
            Assert.EndsWith($"?v={sha[..12]}", url, StringComparison.Ordinal);
            Assert.Equal($"{url}&preset=card", (string?)stub["presets"]!["card"]);
            var file = await GetAsync(host, url);
            Assert.Equal(AssetServer.Immutable, file.Response.Headers.CacheControl!.ToString());
            Assert.Equal(AssetServer.Immutable, (await GetAsync(host, url + "&w=256&fmt=webp")).Response.Headers.CacheControl!.ToString());
        }
    }
}
