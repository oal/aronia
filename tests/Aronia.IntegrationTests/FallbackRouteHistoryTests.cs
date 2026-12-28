using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.TestModel;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// A page served at a fallback route keeps its old fallback address as a redirect when the page above it moves in that
/// locale (docs/spec/03-content-model.md#route-history), on a site in canonical or redirect fallback mode.
/// </summary>
public sealed class FallbackRouteHistoryTests
{
    private static async Task<(string Root, string Section, string Leaf)> SeedAsync(AroniaTestHost host, string site)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        JsonObject Article(string slug, string? parent = null, JsonObject? extra = null) =>
            Entries.Article(slug, "Heading " + slug, author, parent, extra: extra).With("site", site);
        var root = await Entries.CreateAndPublishAsync(host, Article("home"));
        await AddNbAsync(host, root, "hjem");
        var section = await Entries.CreateAndPublishAsync(host, Article("sec", root));
        await AddNbAsync(host, section, "seksjon");
        var leaf = await Entries.CreateAndPublishAsync(host, Article("leaf", section));
        return (root, section, leaf);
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

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_pages_old_address_redirects_when_the_section_above_it_moves_in_that_locale(string site)
    {
        await using var host = await Routes.StartAsync();
        var (_, section, leaf) = await SeedAsync(host, site);
        var old = "/nb/seksjon/leaf";
        var before = (await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json;
        if (site == "canonical")
        {
            Assert.Equal(("entry", leaf), ((string?)before["kind"], (string?)before["entry"]!["id"]));
        }
        else
        {
            Assert.Equal(("redirect", "/en/sec/leaf", 302), ((string?)before["kind"], (string?)before["location"], (int?)before["status"]));
        }

        await RenameNbAsync(host, section, "del");
        var at = "/nb/del/leaf";
        var resolved = (await Routes.ResolveAsync(host, at, site)).Expect(HttpStatusCode.OK).Json;
        if (site == "canonical")
        {
            Assert.Equal(("entry", leaf), ((string?)resolved["kind"], (string?)resolved["entry"]!["id"]));
        }
        else
        {
            Assert.Equal(("redirect", "/en/sec/leaf", 302), ((string?)resolved["kind"], (string?)resolved["location"], (int?)resolved["status"]));
        }

        var redirect = (await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("redirect", at, 301), ((string?)redirect["kind"], (string?)redirect["location"], (int?)redirect["status"]));
        Assert.Contains("r:" + site + ":nb", (await Routes.ResolveAsync(host, old, site)).Header("Cache-Tag")!.Split(','));
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, site, old, at)).Differences);

        // The redirects list and check see the same redirect.
        var list = (await host.Authoring.GetJson($"redirects?site={site}&origin=moved")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(list["items"]!.AsArray(), i => (string?)i!["from"] == old && (string?)i!["locale"] == "nb"
            && (string?)i!["to"]!["entry"] == leaf && (string?)i!["to"]!["url"] == at && (bool?)i!["to"]!["live"] == true);
        var check = (await host.Authoring.GetJson($"redirects/check?site={site}&address={Uri.EscapeDataString(old)}&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("moved", at, 301), ((string?)check["steps"]![0]!["redirect"]!["origin"], (string?)check["steps"]![0]!["redirect"]!["location"], (int?)check["steps"]![0]!["redirect"]!["status"]));
        Assert.Equal(at, (string?)check["steps"]![1]!["address"]);
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_redirect_gives_way_to_a_page_published_at_its_address(string site)
    {
        await using var host = await Routes.StartAsync();
        var (root, section, _) = await SeedAsync(host, site);
        await RenameNbAsync(host, section, "del");
        Assert.Equal(("redirect", "/nb/del/leaf", 301), ((string?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["kind"],
            (string?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["location"],
            (int?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["status"]));

        // Another page is published at the old address: its route supersedes the redirect.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        JsonObject Article(string slug, string? parent = null) => Entries.Article(slug, "Other " + slug, author, parent).With("site", site);
        var other = await Entries.CreateAndPublishAsync(host, Article("seksjon", root));
        await AddNbAsync(host, other, "seksjon");
        var taken = await Entries.CreateAndPublishAsync(host, Article("leaf", other));
        var answer = (await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json;
        if (site == "canonical")
        {
            Assert.Equal(("entry", taken), ((string?)answer["kind"], (string?)answer["entry"]!["id"]));
        }
        else
        {
            Assert.Equal(("redirect", "/en/seksjon/leaf", 302), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE site_id = $1 AND locale = 'nb' AND path = '/nb/seksjon/leaf' AND kind = 'redirect' AND source_entry_id IS NULL", site));
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_redirect_and_a_later_variant_or_moved_back_section_make_no_chain_or_loop(string site)
    {
        await using var host = await Routes.StartAsync();
        var (root, section, leaf) = await SeedAsync(host, site);
        await RenameNbAsync(host, section, "del");
        var old = "/nb/seksjon/leaf";
        var at = "/nb/del/leaf";
        Assert.Equal(at, (string?)(await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json["location"]);

        // A variant of its own in nb: the old fallback address leads straight to the page's own nb URL.
        (await host.Authoring.PostJson($"entries/{leaf}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "blad", ["heading"] = "Blad" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, leaf, new JsonObject { ["locales"] = new JsonArray("nb") });
        var own = "/nb/del/blad";
        Assert.Equal(leaf, await Routes.EntryAtAsync(host, own, site));
        Assert.Equal(("redirect", own, 301), ((string?)(await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json["kind"],
            (string?)(await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json["location"],
            (int?)(await Routes.ResolveAsync(host, old, site)).Expect(HttpStatusCode.OK).Json["status"]));

        // The section moves back: the previous nb fallback address redirects, and no redirect loops or repeats itself.
        await RenameNbAsync(host, section, "seksjon");
        var now = "/nb/seksjon/blad";
        Assert.Equal(leaf, await Routes.EntryAtAsync(host, now, site));
        foreach (var (from, to) in new[] { (old, now), (own, now), ("/nb/del/leaf", now) })
        {
            var reply = (await Routes.ResolveAsync(host, from, site)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(("redirect", to, 301), ((string?)reply["kind"], (string?)reply["location"], (int?)reply["status"]));
        }
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM (SELECT path FROM aronia.routes WHERE site_id = $1 AND locale = 'nb' AND kind = 'redirect' AND source_entry_id IS NULL GROUP BY path HAVING count(*) > 1) d", site));
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, site, old, own, "/nb/del/leaf", now)).Differences);
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_redirect_gives_way_to_a_scheduled_page_at_its_address(string site)
    {
        await using var host = await Routes.StartAsync();
        var (root, section, _) = await SeedAsync(host, site);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        JsonObject Article(string slug, string? parent = null) => Entries.Article(slug, "Other " + slug, author, parent).With("site", site);
        var other = await Entries.CreateAndPublishAsync(host, Article("other", root));
        await AddNbAsync(host, other, "other");
        var otherLeaf = await Entries.CreateAndPublishAsync(host, Article("leaf", other));
        await RenameNbAsync(host, section, "del");
        Assert.Equal("/nb/del/leaf", (string?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["location"]);

        // Another page takes the old address when a scheduled changeset publishes.
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PatchJson($"entries/{other}", new JsonObject
        {
            ["locale"] = "nb",
            ["changeset"] = changeset,
            ["set"] = new JsonObject { ["slug"] = "seksjon" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule",
            new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        Assert.Equal("/nb/del/leaf", (string?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["location"]);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        var answer = (await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json;
        if (site == "canonical")
        {
            Assert.Equal(("entry", otherLeaf), ((string?)answer["kind"], (string?)answer["entry"]!["id"]));
        }
        else
        {
            Assert.Equal(("redirect", "/en/other/leaf", 302), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE site_id = $1 AND locale = 'nb' AND path = '/nb/seksjon/leaf' AND kind = 'redirect' AND source_entry_id IS NULL", site));
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_redirect_gives_way_to_a_preview_page_at_its_address(string site)
    {
        await using var host = await Routes.StartAsync();
        var (root, section, _) = await SeedAsync(host, site);
        await RenameNbAsync(host, section, "del");
        Assert.Equal("/nb/del/leaf", (string?)(await Routes.ResolveAsync(host, "/nb/seksjon/leaf", site)).Expect(HttpStatusCode.OK).Json["location"]);

        // A page in a changeset at the old address answers there in the preview.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var changeset = await Cs.CreateAsync(host);
        JsonObject Article(string slug, string? parent = null) =>
            Entries.Article(slug, "Other " + slug, author, parent, locale: "nb").With("site", site).With("changeset", changeset);
        var other = await Entries.CreateAsync(host, Article("seksjon", root));
        var leaf = await Entries.CreateAsync(host, Article("leaf", other));
        var token = await PreviewTests.PreviewTokenAsync(host, site, shared: false, changeset);
        var preview = (await host.Query.GetJson($"sites/{site}/resolve?path=/nb/seksjon/leaf&locale=nb", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("entry", leaf), ((string?)preview["kind"], (string?)preview["entry"]!["id"]));
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_page_serves_again_when_the_section_moves_back_and_keeps_one_redirect_per_path(string site)
    {
        await using var host = await Routes.StartAsync();
        var (_, section, leaf) = await SeedAsync(host, site);
        var original = "/nb/seksjon/leaf";
        var moved = "/nb/del/leaf";
        await RenameNbAsync(host, section, "del");
        Assert.Equal(moved, (string?)(await Routes.ResolveAsync(host, original, site)).Expect(HttpStatusCode.OK).Json["location"]);
        await RenameNbAsync(host, section, "seksjon");
        var back = (await Routes.ResolveAsync(host, original, site)).Expect(HttpStatusCode.OK).Json;
        if (site == "canonical")
        {
            Assert.Equal(("entry", leaf), ((string?)back["kind"], (string?)back["entry"]!["id"]));
        }
        else
        {
            Assert.Equal(("redirect", "/en/sec/leaf", 302), ((string?)back["kind"], (string?)back["location"], (int?)back["status"]));
        }
        Assert.Equal(("redirect", original, 301), ((string?)(await Routes.ResolveAsync(host, moved, site)).Expect(HttpStatusCode.OK).Json["kind"],
            (string?)(await Routes.ResolveAsync(host, moved, site)).Expect(HttpStatusCode.OK).Json["location"],
            (int?)(await Routes.ResolveAsync(host, moved, site)).Expect(HttpStatusCode.OK).Json["status"]));

        // Moving back and forth again leaves one redirect at each path the page left, and no loop.
        await RenameNbAsync(host, section, "del");
        await RenameNbAsync(host, section, "seksjon");
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM (SELECT path FROM aronia.routes WHERE site_id = $1 AND locale = 'nb' AND kind = 'redirect' AND source_entry_id IS NULL GROUP BY path HAVING count(*) > 1) d", site));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes WHERE site_id = $1 AND locale = 'nb' AND kind = 'redirect' AND source_entry_id IS NULL AND path = $2", site, moved));
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, site, original, moved)).Differences);
    }
}
