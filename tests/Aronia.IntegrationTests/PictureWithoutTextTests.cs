using System.Net;
using System.Text.Json.Nodes;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>pictureWithoutText</c> (docs/spec/06-api.md#references-that-wont-be-live): what goes live shows a picture that has no description. Dry runs and validations
/// say it, and nothing is refused for it.
/// </summary>
public sealed class PictureWithoutTextTests : IDisposable
{
    private readonly string _blobs = Path.Combine(Path.GetTempPath(), "aronia-pictures-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_blobs))
        {
            Directory.Delete(_blobs, recursive: true);
        }
    }

    private Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    private static async Task<string> PictureAsync(AroniaTestHost host, string? alt)
    {
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 48), "Ridge.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = alt } });
    }

    private static List<(string? Entry, string? Path, string? Target, string Locales)> Without(JsonNode answer) =>
        [.. answer["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "pictureWithoutText")
            .Select(w => ((string?)w!["entry"], (string?)w["path"], (string?)w["target"], string.Join(",", JsonAssert.Strings(w["locales"]))))];

    private static async Task<JsonNode> PostAsync(AroniaTestHost host, string path, JsonObject? body = null) =>
        (await host.Authoring.PostJson(path, body ?? [])).Expect(HttpStatusCode.OK).Json;

    [Fact]
    public async Task A_dry_run_and_a_validation_name_the_pictures_without_a_description_and_publishing_goes_ahead()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var bare = await PictureAsync(host, null);
        var described = await PictureAsync(host, "A ridge in the evening");
        var article = await Entries.CreateAsync(host, Entries.Article("walk", "Walk", author, parent: root, extra: new JsonObject { ["hero"] = bare }));
        List<(string?, string?, string?, string)> expected = [(article, "/fields/hero", bare, "en")];

        Assert.Equal(expected, Without(await PostAsync(host, $"entries/{article}/publish?dryRun=true")));
        var validated = await PostAsync(host, $"entries/{article}/validate");
        Assert.True((bool)validated["valid"]!);
        Assert.Equal(expected, Without(validated));

        // A description that goes live with it is enough, and the picture's draft alone isn't.
        (await host.Authoring.PatchJson($"entries/{bare}", new JsonObject { ["set"] = new JsonObject { ["alt"] = "The ridge" } })).Expect(HttpStatusCode.OK);
        Assert.Equal(expected, Without(await PostAsync(host, $"entries/{article}/publish?dryRun=true")));
        Assert.Empty(Without(await PostAsync(host, $"entries/{article}/publish?dryRun=true", new JsonObject { ["with"] = new JsonArray(bare) })));

        // The person was told before: the publish itself goes through without a word.
        Assert.Empty(Without(await PostAsync(host, $"entries/{article}/publish")));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["hero"] = described } })).Expect(HttpStatusCode.OK);
        Assert.Empty(Without(await PostAsync(host, $"entries/{article}/publish?dryRun=true")));
    }

    [Fact]
    public async Task A_changeset_says_it_when_it_is_validated_and_in_the_dry_runs()
    {
        await using var host = await StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var bare = await PictureAsync(host, " ");
        var changeset = await Cs.CreateAsync(host, "Pictures");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = bare }, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        List<(string?, string?, string?, string)> expected = [(root, "/fields/hero", bare, "en")];

        Assert.Equal(expected, Without(await PostAsync(host, $"changesets/{changeset}/validate")));
        Assert.Equal(expected, Without(await PostAsync(host, $"changesets/{changeset}/publish?dryRun=true")));
        Assert.Empty(Without(await PostAsync(host, $"changesets/{changeset}/publish")));
    }
}
