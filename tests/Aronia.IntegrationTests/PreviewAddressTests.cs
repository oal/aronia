using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A layer previews its pages at the addresses publishing it would give them (docs/spec/03-content-model.md#preview), in the
/// shared draft and in a changeset, also below a change the layer drafted to a page or a mount above them.
/// </summary>
public sealed class PreviewAddressTests
{
    private static async Task<string> TokenAsync(AroniaTestHost host, string? changeset) =>
        changeset is null ? await PreviewTests.PreviewTokenAsync(host, "main", shared: true) : await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);

    /// <summary>The entry at a path in the layer's preview, or null for a redirect or nothing.</summary>
    private static async Task<string?> AtAsync(AroniaTestHost host, string token, string path)
    {
        var reply = await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}", PreviewTests.With(token));
        return reply.Status == HttpStatusCode.OK && (string?)reply.Json["kind"] == "entry" ? (string?)reply.Json["entry"]!["id"] : null;
    }

    private static async Task<string?> LayerAsync(AroniaTestHost host, bool shared) => shared ? null : await Cs.CreateAsync(host);

    private static JsonObject In(JsonObject body, string? changeset) => changeset is null ? body : body.With("changeset", changeset);

    /// <summary>Drops a page's draft in a layer: discarded, or the edit undone.</summary>
    private static async Task DropAsync(AroniaTestHost host, string entry, string? layer, string how, JsonObject undo) =>
        (how == "undo" ? await Cs.PatchAsync(host, entry, layer, undo)
            : layer is null ? await host.Authoring.PostConfirmed($"entries/{entry}/drafts/discard", new JsonObject { ["target"] = "shared" })
            : await host.Authoring.PostJson($"entries/{entry}/drafts/discard", new JsonObject { ["changeset"] = layer })).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData(true, "discard")]
    [InlineData(false, "discard")]
    [InlineData(true, "undo")]
    [InlineData(false, "undo")]
    public async Task A_page_below_one_whose_draft_is_dropped_previews_below_its_published_path(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var layer = await LayerAsync(host, shared);
        var child = await Entries.CreateAsync(host, In(Entries.LandingPage("child", "Child", "main", guides), layer));
        var deeper = await Entries.CreateAsync(host, In(Entries.LandingPage("deeper", "Deeper", "main", setup), layer));
        (await Routes.SlugAsync(host, guides, "manuals", layer)).Expect(HttpStatusCode.OK);
        var token = await TokenAsync(host, layer);
        Assert.Equal(child, await AtAsync(host, token, "/manuals/child"));
        Assert.Equal(deeper, await AtAsync(host, token, "/manuals/setup/deeper"));

        await DropAsync(host, guides, layer, how, new JsonObject { ["slug"] = "guides" });

        token = await TokenAsync(host, layer);
        Assert.Equal(child, await AtAsync(host, token, "/guides/child"));
        Assert.Equal(deeper, await AtAsync(host, token, "/guides/setup/deeper"));
        Assert.Null(await AtAsync(host, token, "/manuals/child"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_published_below_one_a_layer_renames_previews_below_the_new_path(bool shared)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var layer = await LayerAsync(host, shared);
        (await Routes.SlugAsync(host, guides, "manuals", layer)).Expect(HttpStatusCode.OK);

        var fresh = await Routes.PageAsync(host, "fresh", guides);

        var token = await TokenAsync(host, layer);
        Assert.Equal(fresh, await AtAsync(host, token, "/manuals/fresh"));
        Assert.Null(await AtAsync(host, token, "/guides/fresh"));
    }

    [Theory]
    [InlineData(true, "discard")]
    [InlineData(false, "discard")]
    [InlineData(true, "undo")]
    [InlineData(false, "undo")]
    public async Task Pages_below_a_mount_a_layer_clears_have_no_address_there(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var layer = await LayerAsync(host, shared);
        var drafted = await Entries.CreateAsync(host, In(Routes.Story("drafted"), layer));
        Assert.Equal(story, await AtAsync(host, await TokenAsync(host, layer), "/news/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, await TokenAsync(host, layer), "/news/2027/drafted"));

        (await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = null })).Expect(HttpStatusCode.OK);
        var later = await Entries.CreateAndPublishAsync(host, Routes.Story("later"));

        var token = await TokenAsync(host, layer);
        Assert.Equal(news, await AtAsync(host, token, "/news"));
        Assert.Null(await AtAsync(host, token, "/news/2027/told"));
        Assert.Null(await AtAsync(host, token, "/news/2027/drafted"));
        Assert.Null(await AtAsync(host, token, "/news/2027/later"));
        // Published, nothing changed.
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/told"));

        // The layer's mount back where the published one is: so are the pages below it.
        await DropAsync(host, settings, layer, how, new JsonObject { ["newsPage"] = news });
        token = await TokenAsync(host, layer);
        Assert.Equal(story, await AtAsync(host, token, "/news/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, token, "/news/2027/drafted"));
        Assert.Equal(later, await AtAsync(host, token, "/news/2027/later"));
    }

    [Theory]
    [InlineData(true, "rename")]
    [InlineData(false, "rename")]
    [InlineData(true, "point")]
    [InlineData(false, "point")]
    public async Task Pages_below_a_mount_a_layer_moves_preview_below_its_new_path(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var other = await Routes.PageAsync(host, "other", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var layer = await LayerAsync(host, shared);
        var drafted = await Entries.CreateAsync(host, In(Routes.Story("drafted"), layer));

        (how == "rename" ? await Routes.SlugAsync(host, news, "other-news", layer) : await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        var later = await Entries.CreateAndPublishAsync(host, Routes.Story("later"));

        var token = await TokenAsync(host, layer);
        var at = how == "rename" ? "/other-news" : "/other";
        Assert.Equal(story, await AtAsync(host, token, at + "/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, token, at + "/2027/drafted"));
        Assert.Equal(later, await AtAsync(host, token, at + "/2027/later"));
        Assert.Null(await AtAsync(host, token, "/news/2027/told"));

        // A story the layer drafts and then doesn't: below the layer's mount again.
        (await Cs.PatchAsync(host, story, layer, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        await DropAsync(host, story, layer, "discard", []);
        Assert.Equal(story, await AtAsync(host, await TokenAsync(host, layer), at + "/2027/told"));

        if (layer is not null)
        {
            // What publishing the changeset gives.
            (await host.Authoring.PostConfirmed($"changesets/{layer}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
            Assert.Equal(story, await Routes.EntryAtAsync(host, at + "/2027/told"));
            Assert.Equal(later, await Routes.EntryAtAsync(host, at + "/2027/later"));
        }
    }
}
