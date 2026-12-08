using System.Net;
using System.Text.Json.Nodes;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// M14-A: images in a preview (docs/spec/07-frontend.md#images-in-a-preview). An asset that isn't published shows in a
/// preview through asset URLs bound to the preview token: valid for that asset's blob while the token is live, served
/// private and never stored, and nothing a published read or another asset can use.
/// </summary>
public sealed class PreviewAssetTests : IDisposable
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

    private static async Task<(HttpStatusCode Status, byte[] Body, HttpResponseMessage Response)> GetAsync(AroniaTestHost host, string url)
    {
        var response = await host.Query.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute), Ct);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct), response);
    }

    /// <summary>An author published without a portrait, whose shared draft names an image that was never published.</summary>
    private static async Task<(string Author, string Asset, string Sha, byte[] Jpeg)> DraftPortraitAsync(AroniaTestHost host)
    {
        var jpeg = MediaTests.Jpeg(640, 480);
        var sha = (string)(await MediaTests.UploadAsync(host, jpeg, "Portrait.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var asset = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["focalPoint"] = new JsonObject { ["x"] = 0.25, ["y"] = 0.75 } }, ["alt"] = "Kari" },
        });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["portrait"] = asset } })).Expect(HttpStatusCode.OK);
        return (author, asset, sha, jpeg);
    }

    [Fact]
    public async Task A_preview_reads_an_unpublished_image_through_a_url_bound_to_its_token_and_served_privately()
    {
        await using var host = await StartAsync();
        var (author, asset, sha, jpeg) = await DraftPortraitAsync(host);
        var token = await PreviewTokenAsync(host);

        var preview = (await host.Query.GetJson($"entries/{author}?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        var url = (string?)preview["fields"]!["portrait"]!["url"] ?? throw new InvalidOperationException($"no portrait url: {preview}");
        Assert.Contains($"/api/query/v1/assets/{asset}/", url, StringComparison.Ordinal);
        Assert.Contains($"v={sha[..12]}", url, StringComparison.Ordinal);
        Assert.Contains("&preview=", url, StringComparison.Ordinal);

        // The file, to anyone holding the URL (an <img> sends no token), never kept by a cache.
        var file = await GetAsync(host, url);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        Assert.Equal(jpeg, file.Body);
        Assert.True(file.Response.Headers.CacheControl!.Private);
        Assert.True(file.Response.Headers.CacheControl.NoStore);
        Assert.Equal("image/jpeg", file.Response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("sandbox", file.Response.Headers.GetValues("Content-Security-Policy").Single());

        // Transforms within the policy work on it as on a published URL (the image helpers append to the stub's url).
        var webp = await GetAsync(host, url + "&w=256&fmt=webp");
        Assert.Equal(HttpStatusCode.OK, webp.Status);
        Assert.Equal("image/webp", webp.Response.Content.Headers.ContentType!.MediaType);
        Assert.True(webp.Response.Headers.CacheControl!.NoStore);
        (await host.Query.GetJson(url + "&h=100")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");

        // The asset read whole in the preview carries the same kind of URL in its blob value.
        var whole = (await host.Query.GetJson($"entries/{asset}?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("&preview=", (string?)whole["fields"]!["blob"]!["url"], StringComparison.Ordinal);

        // Published reads are as before: no draft, no preview parameter, and the plain URL doesn't serve the asset.
        var published = (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(published["fields"]!["portrait"]);
        (await host.Query.GetJson(url[..url.IndexOf("&preview=", StringComparison.Ordinal)])).Problem(HttpStatusCode.NotFound, "not_found", "asset");
    }

    [Fact]
    public async Task A_preview_asset_url_is_good_for_its_asset_and_token_only_and_ends_with_the_token()
    {
        await using var host = await StartAsync();
        var (author, asset, _, _) = await DraftPortraitAsync(host);
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        var token = (string)created["secret"]!;
        var url = (string)(await host.Query.GetJson($"entries/{author}?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!["portrait"]!["url"]!;
        var grant = url[(url.IndexOf("&preview=", StringComparison.Ordinal) + "&preview=".Length)..];

        // Tampered with, or moved to another asset (the MAC covers the asset, blob, focal point, token and expiry): not found.
        var tampered = url[..^1] + (url[^1] == 'A' ? 'B' : 'A');
        (await host.Query.GetJson(tampered)).Problem(HttpStatusCode.NotFound, "not_found", "asset");
        var other = await Entries.CreateAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "None" } });
        (await host.Query.GetJson($"assets/{other}/x.jpg?preview={grant}")).Problem(HttpStatusCode.NotFound, "not_found", "asset");
        var parts = grant.Split('~');
        parts[3] = "0.5";
        (await host.Query.GetJson($"assets/{asset}/x.jpg?preview={string.Join('~', parts)}")).Problem(HttpStatusCode.NotFound, "not_found", "asset");

        // Revoked: the token's URLs stop working at once on this replica (M14-A2: the revoke drops the by-id cache too),
        // with no clock moved past the authenticator's cache.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, url)).Status);
        (await host.Authoring.PostJson($"tokens/{(string)created["token"]!["id"]!}/revoke", new JsonObject())).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson(url)).Problem(HttpStatusCode.NotFound, "not_found", "asset");

        // Expired: a URL never outlives its token.
        var second = await PreviewTokenAsync(host);
        var url2 = (string)(await host.Query.GetJson($"entries/{author}?site=main", PreviewTests.With(second))).Expect(HttpStatusCode.OK).Json["fields"]!["portrait"]!["url"]!;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, url2)).Status);
        host.Clock.Advance(TimeSpan.FromHours(2));
        (await host.Query.GetJson(url2)).Problem(HttpStatusCode.NotFound, "not_found", "asset");
    }

    private static async Task<string> PreviewTokenAsync(AroniaTestHost host) =>
        (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
}
