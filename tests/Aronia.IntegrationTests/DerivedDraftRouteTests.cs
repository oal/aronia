using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The routes a page drafted in a layer gives the pages below it there (docs/spec/03-content-model.md#routes) last as long as
/// its draft: publishing a page below it, or undoing a draft of one, doesn't take them away.
/// </summary>
public sealed class DerivedDraftRouteTests
{
    private static Task<string?> PathAsync(AroniaTestHost host, string entry, string changeset) =>
        Database.ScalarTextAsync(host, "SELECT path FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'", entry, changeset);

    [Theory]
    [InlineData("heading")]
    [InlineData("slug")]
    [InlineData("discard")]
    public async Task A_page_below_one_a_changeset_renames_keeps_its_route_there(string change)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var deep = await Routes.PageAsync(host, "deep", setup);
        var changeset = await Cs.CreateAsync(host);
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", "main", setup).With("changeset", changeset));
        (await Routes.SlugAsync(host, guides, "manuals", changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("/manuals/setup/drafted", await PathAsync(host, drafted, changeset));

        (await Cs.PatchAsync(host, setup, null, change == "slug" ? new JsonObject { ["slug"] = "start" } : new JsonObject { ["heading"] = "Other" })).Expect(HttpStatusCode.OK);
        if (change == "discard")
        {
            (await host.Authoring.PostConfirmed($"entries/{setup}/drafts/discard", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        }
        else
        {
            await Routes.PublishAsync(host, setup);
        }

        var segment = change == "slug" ? "start" : "setup";
        Assert.Equal($"/manuals/{segment}", await PathAsync(host, setup, changeset));
        Assert.Equal($"/manuals/{segment}/deep", await PathAsync(host, deep, changeset));
        Assert.Equal($"/manuals/{segment}/drafted", await PathAsync(host, drafted, changeset));
    }
}
