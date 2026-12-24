using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// When a canonical route and a hidden fallback route share a path, the old address belongs to the page that was served
/// there: after a section or mount move and a rename of the canonical page, and after two fallback pages swap slugs
/// (docs/spec/03-content-model.md#route-history).
/// </summary>
public sealed class SharedFallbackRouteHistoryTests
{
    private const string Site = "canonical";

    private static async Task<(string Root, string Section, Func<string, string?, Task<string>> Make)> SeedAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        Task<string> Make(string slug, string? parent) =>
            Entries.CreateAndPublishAsync(host, Entries.Article(slug, "Heading " + slug, author, parent).With("site", Site));
        var root = await Make("home", null);
        await AddNbAsync(host, root, "hjem");
        var section = await Make("sec", root);
        await AddNbAsync(host, section, "seksjon");
        return (root, section, Make);
    }

    private static async Task AddNbAsync(AroniaTestHost host, string entry, string slug)
    {
        (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Heading " + slug },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, entry, new JsonObject { ["locales"] = new JsonArray("nb") });
    }

    private static async Task RenameNbAsync(AroniaTestHost host, string entry, string slug)
    {
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject
        {
            ["locale"] = "nb",
            ["set"] = new JsonObject { ["slug"] = slug },
        })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, entry, new JsonObject { ["locales"] = new JsonArray("nb") });
    }

    private static async Task<JsonObject> ResolveAsync(AroniaTestHost host, string path, string site = Site) =>
        (await Routes.ResolveAsync(host, path, site)).Expect(HttpStatusCode.OK).Json;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shared_old_tree_address_belongs_to_the_canonical_page_after_the_section_moves_and_it_is_renamed(bool canonicalFirst)
    {
        await using var host = await Routes.StartAsync();
        var (_, section, make) = await SeedAsync(host);
        string c, f;
        if (canonicalFirst)
        {
            c = await make("cee", section);
            await AddNbAsync(host, c, "x");
            f = await make("x", section);
        }
        else
        {
            f = await make("x", section);
            c = await make("cee", section);
            await AddNbAsync(host, c, "x");
        }
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/seksjon/x"))["entry"]!["id"]);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RenameNbAsync(host, section, "del");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RenameNbAsync(host, c, "ny");

        var answer = await ResolveAsync(host, "/nb/seksjon/x");
        Assert.Equal(("redirect", "/nb/del/ny", 301), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/del/ny"))["entry"]!["id"]);
        Assert.Equal(f, (string?)(await ResolveAsync(host, "/nb/del/x"))["entry"]!["id"]);
    }

    [Fact]
    public async Task A_shared_old_mounted_address_belongs_to_the_canonical_page_after_the_mount_moves_and_it_is_renamed()
    {
        EditedModel.Use(m => m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical");
        await using var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.SettingsAsync(host, news, "docs");
        var f = await Entries.CreateAndPublishAsync(host, Routes.Story("x", site: "docs", locale: "en"));
        var c = await Entries.CreateAndPublishAsync(host, Routes.Story("cee", site: "docs", locale: "en"));
        await AddNbAsync(host, c, "x");
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/news/2027/x", "docs"))["entry"]!["id"]);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        // The earlier redirects below the moved mount know both pages at the shared path, canonical first.
        await using (var session = await host.Services.GetRequiredService<Aronia.Storage.IStorage>().BeginAsync(TestContext.Current.CancellationToken))
        {
            var rows = await session.Content.GetPathsBehindPrefixRedirectsAsync("docs", "nb", ["/nb/news"], [], host.Clock.GetUtcNow(), TestContext.Current.CancellationToken);
            Assert.Equal([(c, "canonical"), (f, "fallback")],
                rows.Select(r => (r.EntryId.ToString(), r.LeftKind ?? "")).ToArray());
        }

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RenameNbAsync(host, c, "ny");

        var answer = await ResolveAsync(host, "/nb/news/2027/x", "docs");
        Assert.Equal(("redirect", "/nb/blog/2027/ny", 301), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/blog/2027/ny", "docs"))["entry"]!["id"]);
        Assert.Equal(f, (string?)(await ResolveAsync(host, "/nb/blog/2027/x", "docs"))["entry"]!["id"]);
    }

    [Fact]
    public async Task A_hidden_fallback_exposed_when_the_page_over_it_leaves_keeps_the_old_address_when_the_section_moves()
    {
        await using var host = await Routes.StartAsync();
        var (_, section, make) = await SeedAsync(host);
        var c = await make("cee", section);
        await AddNbAsync(host, c, "x");
        var f = await make("x", section);
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/seksjon/x"))["entry"]!["id"]);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RenameNbAsync(host, c, "y");
        Assert.Equal(f, (string?)(await ResolveAsync(host, "/nb/seksjon/x"))["entry"]!["id"]);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RenameNbAsync(host, section, "del");
        var answer = await ResolveAsync(host, "/nb/seksjon/x");
        Assert.Equal(("redirect", "/nb/del/x", 301), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        Assert.Equal(f, (string?)(await ResolveAsync(host, "/nb/del/x"))["entry"]!["id"]);
        Assert.Equal(c, (string?)(await ResolveAsync(host, "/nb/del/y"))["entry"]!["id"]);
    }

    [Fact]
    public async Task Two_fallback_pages_that_swap_slugs_leave_no_history_redirect_at_their_live_paths()
    {
        await using var host = await Routes.StartAsync();
        var (_, section, make) = await SeedAsync(host);
        var a = await make("a", section);
        var b = await make("b", section);
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, a, "b", changeset)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, b, "a", changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal(b, (string?)(await ResolveAsync(host, "/nb/seksjon/a"))["entry"]!["id"]);
        Assert.Equal(a, (string?)(await ResolveAsync(host, "/nb/seksjon/b"))["entry"]!["id"]);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes WHERE site_id = $1 AND path IN ('/nb/seksjon/a', '/nb/seksjon/b', '/sec/a', '/sec/b') AND kind = 'redirect' AND source_entry_id IS NULL", Site));
        var redirects = (await host.Authoring.GetJson($"redirects?site={Site}&origin=moved")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(redirects["items"]!.AsArray(), i =>
            (string?)i!["from"] is "/nb/seksjon/a" or "/nb/seksjon/b" or "/sec/a" or "/sec/b");
    }
}
