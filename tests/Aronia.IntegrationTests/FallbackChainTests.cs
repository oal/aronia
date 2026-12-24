using System.Net;
using System.Text.Json.Nodes;
using Aronia.IntegrationTests.Reading;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fallback routes choose the page's canonical route further along the locale's chain, never another locale's fallback
/// route: a three-locale chain and two locales naming each other before en, in canonical and redirect fallback modes,
/// before and after a section moves in the only locale where the page is live (docs/spec/03-content-model.md#fallback-and-routes).
/// </summary>
public sealed class FallbackChainTests
{
    private static JsonObject Page(string site, string slug, string? parent = null) => new JsonObject
    {
        ["type"] = "gallery",
        ["site"] = site,
        ["locale"] = "en",
        ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Heading " + slug },
    }.WithParent(parent);

    private static async Task<(string Section, string Leaf)> SeedAsync(AroniaTestHost host, string site)
    {
        var root = await Entries.CreateAndPublishAsync(host, Page(site, "home"));
        var section = await Entries.CreateAndPublishAsync(host, Page(site, "sec").WithParent(root));
        var leaf = await Entries.CreateAndPublishAsync(host, Page(site, "leaf").WithParent(section));
        return (section, leaf);
    }

    private static Task<AroniaTestHost> StartAsync(string site) => site switch
    {
        "chaincanonical" => AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ChainCanonicalSite>()),
        "chainredirect" => AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ChainRedirectSite>()),
        "mutualcanonical" => AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<MutualCanonicalSite>()),
        "mutualredirect" => AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<MutualRedirectSite>()),
        _ => throw new InvalidOperationException($"Unknown site '{site}'."),
    };

    private static async Task AssertFallbackAnswerAsync(AroniaTestHost host, string site, bool redirects, string path, string locale, string leaf, string newPrefix)
    {
        var json = (await Routes.ResolveAsync(host, path, site)).Expect(HttpStatusCode.OK).Json;
        if (redirects)
        {
            Assert.Equal(("redirect", newPrefix, 302, "en"),
                ((string?)json["kind"], (string?)json["location"], (int?)json["status"], (string?)json["locale"]));
        }
        else
        {
            Assert.Equal(("entry", leaf, "en", locale, path, newPrefix, "en"),
                ((string?)json["kind"], (string?)json["entry"]!["id"], (string?)json["entry"]!["locale"], (string?)json["route"]!["locale"],
                    (string?)json["route"]!["path"], (string?)json["route"]!["canonical"], (string?)json["route"]!["canonicalLocale"]));
        }
    }

    [Theory]
    [InlineData("chaincanonical", false)]
    [InlineData("chainredirect", true)]
    [InlineData("mutualcanonical", false)]
    [InlineData("mutualredirect", true)]
    public async Task A_fallback_route_answers_from_the_canonical_route_before_and_after_a_move(string site, bool redirects)
    {
        await using var host = await StartAsync(site);
        var (section, leaf) = await SeedAsync(host, site);

        await AssertFallbackAnswerAsync(host, site, redirects, "/nb/sec/leaf", "nb", leaf, "/sec/leaf");
        await AssertFallbackAnswerAsync(host, site, redirects, "/nn/sec/leaf", "nn", leaf, "/sec/leaf");
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, site, "/nb/sec/leaf", "/nn/sec/leaf")).Differences);

        // Moving the section in en moves the page's fallback routes in both other locales.
        (await host.Authoring.PatchJson($"entries/{section}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["slug"] = "del" },
        })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, section, new JsonObject { ["locales"] = new JsonArray("en") });

        // Each old fallback address points to the page's new fallback address in its own locale.
        Assert.Equal(("redirect", "/nb/del/leaf", 301, "nb"), RedirectOf((await Routes.ResolveAsync(host, "/nb/sec/leaf", site)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("redirect", "/nn/del/leaf", 301, "nn"), RedirectOf((await Routes.ResolveAsync(host, "/nn/sec/leaf", site)).Expect(HttpStatusCode.OK).Json));

        await AssertFallbackAnswerAsync(host, site, redirects, "/nb/del/leaf", "nb", leaf, "/del/leaf");
        await AssertFallbackAnswerAsync(host, site, redirects, "/nn/del/leaf", "nn", leaf, "/del/leaf");
        var canonical = (await Routes.ResolveAsync(host, "/del/leaf", site)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("entry", leaf, "en", "/del/leaf"),
            ((string?)canonical["kind"], (string?)canonical["entry"]!["id"], (string?)canonical["entry"]!["locale"], (string?)canonical["route"]!["path"]));
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, site, "/nb/sec/leaf", "/nb/del/leaf", "/nn/sec/leaf", "/nn/del/leaf", "/del/leaf")).Differences);
    }

    private static (string? Kind, string? Location, int? Status, string? Locale) RedirectOf(JsonNode json) =>
        ((string?)json["kind"], (string?)json["location"], (int?)json["status"], (string?)json["locale"]);
}

internal static class FallbackPageExtensions
{
    public static JsonObject WithParent(this JsonObject body, string? parent)
    {
        if (parent is not null)
        {
            body["parent"] = parent;
        }
        return body;
    }
}
