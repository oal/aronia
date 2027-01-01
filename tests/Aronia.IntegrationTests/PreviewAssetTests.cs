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

    private static async Task<string> UploadAsync(AroniaTestHost host, int width) =>
        (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(width, 300), $"Image {width}.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;

    private static JsonObject Blob(string sha) => new() { ["sha256"] = sha };

    private static async Task<string> UrlAsync(AroniaTestHost host, string asset, string token) =>
        (string)(await host.Query.GetJson($"entries/{asset}?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;

    private static async Task ServesAsync(AroniaTestHost host, string url) => Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, url)).Status);

    private static async Task GoneAsync(AroniaTestHost host, string url) => (await host.Query.GetJson(url)).Problem(HttpStatusCode.NotFound, "not_found", "asset");

    [Fact]
    public async Task A_shared_drafts_old_file_stops_working_at_once_when_the_file_is_replaced_and_when_the_asset_is_gone()
    {
        await using var host = await StartAsync();
        var (author, asset, _, _) = await DraftPortraitAsync(host);
        var token = await PreviewTokenAsync(host);
        var first = await UrlAsync(host, asset, token);
        await ServesAsync(host, first);

        // The author no longer names the asset, but the preview still has it: the token reads it by id.
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["portrait"] = null })).Expect(HttpStatusCode.OK);
        await ServesAsync(host, first);

        // No clock is moved: nothing remembers what the preview had.
        (await Cs.PatchAsync(host, asset, null, new JsonObject { ["blob"] = Blob(await UploadAsync(host, 500)) })).Expect(HttpStatusCode.OK);
        await GoneAsync(host, first);
        await GoneAsync(host, first + "&w=256&fmt=webp");
        var second = await UrlAsync(host, asset, token);
        await ServesAsync(host, second);

        (await Cs.PatchAsync(host, asset, null, new JsonObject { ["blob"] = null })).Expect(HttpStatusCode.OK);
        await GoneAsync(host, second);
    }

    [Fact]
    public async Task A_changesets_file_stops_working_when_the_changeset_lets_go_of_it_and_never_works_for_another_stack()
    {
        await using var host = await StartAsync();
        var (published, drafted) = (await UploadAsync(host, 400), await UploadAsync(host, 500));
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = Blob(published), ["alt"] = "Kari" } });
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, asset, cs, new JsonObject { ["blob"] = Blob(drafted) })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, cs);
        var url = await UrlAsync(host, asset, token);
        Assert.Contains(drafted, url, StringComparison.Ordinal);
        await ServesAsync(host, url);

        // A token of what is published only is bound to the published file.
        var live = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["published"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var liveUrl = await UrlAsync(host, asset, live);
        Assert.Contains(published, liveUrl, StringComparison.Ordinal);
        await ServesAsync(host, liveUrl);

        (await host.Authoring.PostJson($"entries/{asset}/drafts/discard", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        await GoneAsync(host, url);
        await ServesAsync(host, await UrlAsync(host, asset, token));
        await ServesAsync(host, liveUrl);
    }

    [Fact]
    public async Task A_merged_stack_serves_the_file_its_layers_give_together_and_lets_go_of_it_at_once()
    {
        await using var host = await StartAsync();
        var (published, drafted, replaced) = (await UploadAsync(host, 400), await UploadAsync(host, 500), await UploadAsync(host, 600));
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = Blob(published), ["alt"] = "Kari" } });
        var cs = await Cs.CreateAsync(host);
        // The changeset, forked from what is published, has the published file; the merge has the shared draft's.
        (await Cs.PatchAsync(host, asset, cs, new JsonObject { ["alt"] = "Kari at work" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, asset, null, new JsonObject { ["blob"] = Blob(drafted) })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);
        var url = await UrlAsync(host, asset, token);
        Assert.Contains(drafted, url, StringComparison.Ordinal);
        await ServesAsync(host, url);
        await ServesAsync(host, url);

        (await Cs.PatchAsync(host, asset, null, new JsonObject { ["blob"] = Blob(replaced) })).Expect(HttpStatusCode.OK);
        await GoneAsync(host, url);
        var second = await UrlAsync(host, asset, token);
        Assert.Contains(replaced, second, StringComparison.Ordinal);
        await ServesAsync(host, second);

        // The layer above takes the file over.
        var own = await UploadAsync(host, 700);
        (await Cs.PatchAsync(host, asset, cs, new JsonObject { ["blob"] = Blob(own) })).Expect(HttpStatusCode.OK);
        await GoneAsync(host, second);
        var third = await UrlAsync(host, asset, token);
        Assert.Contains(own, third, StringComparison.Ordinal);
        await ServesAsync(host, third);
    }

    [Fact]
    public async Task Each_side_of_a_published_changeset_serves_its_own_file()
    {
        await using var host = await StartAsync();
        var (before, after) = (await UploadAsync(host, 400), await UploadAsync(host, 500));
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = Blob(before), ["alt"] = "Kari" } });
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, asset, cs, new JsonObject { ["blob"] = Blob(after) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{cs}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        foreach (var (side, sha) in new[] { ("before", before), ("after", after) })
        {
            var url = await UrlAsync(host, asset, await VersionOverlayTests.TokenAsync(host, cs, side, "main"));
            Assert.Contains(sha, url, StringComparison.Ordinal);
            await ServesAsync(host, url);
        }
    }

    private static async Task<string> PreviewTokenAsync(AroniaTestHost host) =>
        (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
}
