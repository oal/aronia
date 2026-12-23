using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Reading;
using Aronia.TestStorage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Reading;

/// <summary>
/// A site whose fallback chains don't include each other (`nn → nb`, `nb → en`): references resolve in the transitive
/// reading chain (`nn, nb, en`), so a required reference, a shared component's required reference, a link and
/// breadcrumbs all resolve through the reading locale's fallbacks.
/// </summary>
public sealed class ReferenceChainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Include(nameof(Essay.Author), nameof(Essay.Related), nameof(Essay.More), nameof(Essay.Parts))]
    private sealed class ChainEssayTemplate;

    [Include(nameof(ChainCard.Person))]
    private sealed class ChainCardView;

    private static readonly ReadIncludes Includes = ReadIncludes.From([(typeof(Essay), typeof(ChainEssayTemplate)), (typeof(ChainCard), typeof(ChainCardView))]);

    private sealed record Seed(string Person, string Home, string Target, string Card, string Source);

    private static async Task<string> CreateAsync(AroniaTestHost host, JsonObject body)
    {
        var reply = await host.Authoring.PostJson("entries", body);
        reply.Expect(HttpStatusCode.Created);
        return (string)reply.Json["entry"]!["id"]!;
    }

    private static async Task PublishAsync(AroniaTestHost host, string id, string? locale = null)
    {
        var body = locale is null ? null : new JsonObject { ["locales"] = new JsonArray(locale) };
        (await host.Authoring.PostJson($"entries/{id}/publish", body)).Expect(HttpStatusCode.OK);
    }

    private static async Task AddLocaleAsync(AroniaTestHost host, string id, string locale, JsonObject fields)
    {
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = locale, ["fields"] = fields })).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id, locale);
    }

    private static async Task<AroniaTestHost> StartAsync()
    {
        return await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ChainSite>());
    }

    private static async Task<Seed> SeedAsync(AroniaTestHost host)
    {
        var person = await CreateAsync(host, new JsonObject
        {
            ["type"] = "person", ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = "Nora", ["bio"] = "Skriver en" },
        });
        await PublishAsync(host, person);
        var home = await CreateAsync(host, new JsonObject
        {
            ["type"] = "gallery", ["site"] = "chains", ["locale"] = "en", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Hjem en" },
        });
        await PublishAsync(host, home);
        await AddLocaleAsync(host, home, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem nb" });
        await AddLocaleAsync(host, home, "nn", new JsonObject { ["slug"] = "hjem-nn", ["heading"] = "Hjem nn" });
        // The link and expanded-reference target is live in en only.
        var target = await CreateAsync(host, new JsonObject
        {
            ["type"] = "gallery", ["site"] = "chains", ["parent"] = home, ["locale"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "target", ["heading"] = "Target en" },
        });
        await PublishAsync(host, target);
        // The shared component is live in nb (with its required person live in en only), on a page live in nb.
        var card = await CreateAsync(host, new JsonObject
        {
            ["type"] = "chainCard", ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "Kort en", ["person"] = new JsonObject { ["id"] = person } },
        });
        await PublishAsync(host, card);
        await AddLocaleAsync(host, card, "nb", new JsonObject { ["heading"] = "Kort nb" });
        var source = await CreateAsync(host, new JsonObject
        {
            ["type"] = "essay", ["site"] = "chains", ["parent"] = home, ["locale"] = "nb",
            ["fields"] = new JsonObject
            {
                ["slug"] = "source", ["heading"] = "Kilde nb", ["kind"] = "guide", ["publishedOn"] = "2027-01-01",
                ["author"] = new JsonObject { ["id"] = person },
                ["related"] = new JsonObject { ["id"] = target },
                ["more"] = new JsonObject { ["kind"] = "internal", ["ref"] = target },
                ["parts"] = new JsonArray(new JsonObject { ["type"] = "chainCard", ["key"] = "card", ["ref"] = card }),
            },
        });
        await PublishAsync(host, source);
        return new Seed(person, home, target, card, source);
    }

    private static void Stub(JsonNode? sys, string? title, string? url, string? locale) =>
        Assert.Equal((title, url, locale), ((string?)sys!["title"], (string?)sys!["url"], (string?)sys!["locale"]));

    private static async Task<string[]> EventTagsAsync(AroniaTestHost host, string type, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT cache_tags FROM aronia.events WHERE type = $1 AND entry_id = $2::uuid ORDER BY position DESC LIMIT 1", type, Guid.Parse(entry));
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct), $"no {type} event for {entry}");
        return TestDb.Texts(reader, 0);
    }

    private static async Task<AroniaTestHost> AddOriginsAsync()
    {
        var host = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ChainSite>().AddSite<ChainHostSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Sites:chainhosts:Locales:en:Origin"] = "https://www.example.com",
            ["Aronia:Sites:chainhosts:Locales:nb:Origin"] = "https://www.example.no",
            ["Aronia:Sites:chainhosts:Locales:nn:Origin"] = "https://www.example.nn",
        });
        return host;
    }

    [Fact]
    public async Task A_reading_chain_resolves_required_references_shared_components_links_and_breadcrumbs()
    {
        await using var host = await StartAsync();
        var seed = await SeedAsync(host);
        // REST: resolve in nn serves the nb document with its references resolved through nn, nb, en.
        var rest = (await host.Query.GetJson($"sites/chains/resolve?path=/nn/source")).Expect(HttpStatusCode.OK);
        var entry = rest.Json["entry"]!;
        Assert.Equal(("nb", "nn", "Kilde nb"), ((string?)entry["locale"], (string?)entry["sys"]!["requestedLocale"], (string?)entry["fields"]!["heading"]));
        var fields = entry["fields"]!;
        Assert.Equal("Nora", (string?)fields["author"]!["sys"]!["title"]);
        Stub(fields["related"]!["sys"], "Target en", "/en/target", "en");
        Assert.Equal("/en/target", (string?)fields["more"]!["url"]);
        Assert.Equal("en", (string?)fields["more"]!["locale"]);
        var card = fields["parts"]!.AsArray().Single()!;
        Assert.Equal("chainCard", (string?)card["type"]);
        Assert.Equal(("nb", "Kort nb"), ((string?)card["sys"]!["locale"], (string?)card["fields"]!["heading"]));
        Assert.Equal("Nora", (string?)card["fields"]!["person"]!["sys"]!["title"]);
        var crumbs = rest.Json["breadcrumbs"]!.AsArray();
        var crumb = Assert.Single(crumbs);
        Assert.Equal(("Hjem nn", "/nn", "nn"), ((string?)crumb!["sys"]!["title"], (string?)crumb["sys"]!["url"], (string?)crumb["sys"]!["locale"]));
        Assert.Contains($"e:{seed.Source}", rest.Header("Cache-Tag")!.Split(','));

        // Expanded references use the reading chain too.
        var expanded = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn&select=" +
            Uri.EscapeDataString("author{name,bio},related{heading},parts{...chainCard{heading,person{name}}}"))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Nora", "Skriver en"), ((string?)expanded["author"]!["fields"]!["name"], (string?)expanded["author"]!["fields"]!["bio"]));
        Assert.Equal("Target en", (string?)expanded["related"]!["fields"]!["heading"]);
        Assert.Equal("en", (string?)expanded["related"]!["locale"]);
        var expandedCard = expanded["parts"]!.AsArray().Single()!;
        Assert.Equal("Kort nb", (string?)expandedCard["fields"]!["heading"]);
        Assert.Equal("Nora", (string?)expandedCard["fields"]!["person"]!["sys"]!["title"]);

        // Typed reads in process.
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "chains", Locale = "nn" }, Includes, Ct);
        var typed = (await reader.EntryAsync<Essay>(Guid.Parse(seed.Source), cancellationToken: Ct))!;
        Assert.Equal(("nb", "nn", "Kilde nb"), (typed.Locale, typed.RequestedLocale, typed.Title));
        Assert.Equal(("Nora", "/en/target", "en"), (typed.Entry.Author!.Title, typed.Entry.Related!.Url, typed.Entry.Related!.UrlLocale));
        Assert.Equal("/en/target", typed.Entry.More!.Url);
        Assert.Equal("en", typed.Entry.More!.UrlLocale);
        Assert.Equal("Kort nb", Assert.IsType<ChainCard>(typed.Entry.Parts[0].Value).Heading);
        Assert.Equal("Nora", Assert.IsType<ChainCard>(typed.Entry.Parts[0].Value).Person!.Title);

        // GraphQL reads through the same engine.
        var graph = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""
                { entry(id: "{{seed.Source}}", site: "chains", locale: "nn") {
                    __typename
                    ... on Essay {
                      locale heading
                      author { name bio sys { title url locale } }
                      related { ... on Gallery { heading sys { title url locale } } }
                      more { url locale ref { ... on Gallery { sys { title url locale } } } }
                      parts { ... on ChainCard { heading person { name sys { title url locale } } } }
                    } } }
                """,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graph["errors"]);
        var gql = graph["data"]!["entry"]!;
        Assert.Equal(("nb", "Kilde nb"), ((string?)gql["locale"], (string?)gql["heading"]));
        Assert.Equal(("Nora", "Skriver en"), ((string?)gql["author"]!["name"], (string?)gql["author"]!["bio"]));
        Assert.Equal("Target en", (string?)gql["related"]!["heading"]);
        Stub(gql["related"]!["sys"], "Target en", "/en/target", "en");
        Assert.Equal(("/en/target", "en"), ((string?)gql["more"]!["url"], (string?)gql["more"]!["locale"]));
        Assert.Equal(("Kort nb", "Nora"), ((string?)gql["parts"]![0]!["heading"], (string?)gql["parts"]![0]!["person"]!["name"]));

        // A shared draft is visible through the reading chain in preview, on every surface.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Preview" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{seed.Target}", new JsonObject
        {
            ["changeset"] = changeset, ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Target utkast" },
        })).Expect(HttpStatusCode.OK);
        var token = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject
        {
            ["site"] = "chains", ["shared"] = true, ["changesets"] = new JsonArray(changeset),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        void Preview(HttpRequestMessage r) => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var previewed = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn", Preview)).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Target utkast", (string?)previewed["related"]!["sys"]!["title"]);
        Assert.Equal("Target utkast", (string?)previewed["more"]!["ref"]!["sys"]!["title"]);
        var previewReader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "chains", Locale = "nn", PreviewToken = token }, Includes, Ct);
        var previewTyped = (await previewReader.EntryAsync<Essay>(Guid.Parse(seed.Source), cancellationToken: Ct))!;
        Assert.Equal("Target utkast", previewTyped.Entry.Related!.Title);
        var previewGraph = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ entry(id: "{{seed.Source}}", site: "chains", locale: "nn") { ... on Essay { related { ... on Gallery { sys { title } } } } } }""",
        }, Preview)).Expect(HttpStatusCode.OK).Json;
        Assert.Null(previewGraph["errors"]);
        Assert.Equal("Target utkast", (string?)previewGraph["data"]!["entry"]!["related"]!["sys"]!["title"]);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);

        // Publishing the link target in nb then nn purges the source page and changes what it shows.
        await AddLocaleAsync(host, seed.Target, "nb", new JsonObject { ["slug"] = "maal", ["heading"] = "Maal nb" });
        Assert.Contains($"e:{seed.Source}", await EventTagsAsync(host, "entry.published", seed.Target));
        fields = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Stub(fields["more"]!["ref"]!["sys"], "Maal nb", "/nb/maal", "nb");
        Assert.Equal(("/nb/maal", "nb"), ((string?)fields["more"]!["url"], (string?)fields["more"]!["locale"]));
        await AddLocaleAsync(host, seed.Target, "nn", new JsonObject { ["slug"] = "maal-nn", ["heading"] = "Maal nn" });
        Assert.Contains($"e:{seed.Source}", await EventTagsAsync(host, "entry.published", seed.Target));
        fields = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Stub(fields["more"]!["ref"]!["sys"], "Maal nn", "/nn/maal-nn", "nn");

        // Publishing the required reference's target (shared person) in nb then nn purges its referrers and resolves
        // deeper in the reading chain.
        await AddLocaleAsync(host, seed.Person, "nb", new JsonObject { ["bio"] = "Skriver nb" });
        var personTags = await EventTagsAsync(host, "entry.published", seed.Person);
        Assert.Contains($"e:{seed.Source}", personTags);
        Assert.Contains($"e:{seed.Card}", personTags);
        Assert.Contains("l:chains:person:nn", personTags);
        expanded = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn&select=" +
            Uri.EscapeDataString("author{bio},parts{...chainCard{heading,person{bio}}}"))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Skriver nb", (string?)expanded["author"]!["fields"]!["bio"]);
        Assert.Equal("Skriver nb", (string?)expanded["parts"]![0]!["fields"]!["person"]!["fields"]!["bio"]);
        await AddLocaleAsync(host, seed.Person, "nn", new JsonObject { ["bio"] = "Skriver nn" });
        Assert.Contains($"e:{seed.Source}", await EventTagsAsync(host, "entry.published", seed.Person));
        expanded = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn&select=" +
            Uri.EscapeDataString("author{bio},parts{...chainCard{heading,person{bio}}}"))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Skriver nn", (string?)expanded["author"]!["fields"]!["bio"]);
        Assert.Equal("Skriver nn", (string?)expanded["parts"]![0]!["fields"]!["person"]!["fields"]!["bio"]);
    }

    [Fact]
    public async Task Counts_and_hidden_breadcrumbs_are_purged_through_the_reading_chain()
    {
        await using var host = await StartAsync();
        var seed = await SeedAsync(host);
        // A count by the reference resolves the person through nn, nb, en, so its answer carries the person type's list
        // tag for nn and its stub's entry tag.
        var listing = await host.Query.GetJson("entries?site=chains&type=essay&locale=nn");
        listing.Expect(HttpStatusCode.OK);
        Assert.True(listing.Json["items"]!.AsArray().Count == 1, listing.Json.ToJsonString());
        var counts = await host.Query.GetJson("entries/counts?site=chains&type=essay&by=author&locale=nn");
        counts.Expect(HttpStatusCode.OK);
        Assert.True(counts.Json["items"]!.AsArray().Count == 1, counts.Json.ToJsonString());
        Assert.Contains("l:chains:person:nn", counts.Header("Cache-Tag")!.Split(','));
        Assert.Contains($"e:{seed.Person}", counts.Header("Cache-Tag")!.Split(','));
        // The target page is live in en only: its visibility change emits the route tag of nn too (hidden breadcrumbs
        // and pages read through the reading chain), and the source's tag as a referrer.
        (await host.Authoring.PostJson($"entries/{seed.Target}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        var tags = await EventTagsAsync(host, "entry.visibilityChanged", seed.Target);
        Assert.Contains("r:chains:nn", tags);
        Assert.Contains("l:chains:gallery:nn", tags);
        Assert.Contains($"e:{seed.Source}", tags);
        // The en target's document is now hidden; the reading chain's first document decides and shadows a later none.
        var hidden = (await host.Query.GetJson($"entries/{seed.Source}?site=chains&locale=nn&select=related,more")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Null(hidden["related"]);
        Assert.Null(hidden["more"]);
    }

    [Fact]
    public async Task A_host_per_locale_targets_url_uses_the_reading_chain()
    {
        await using var host = await AddOriginsAsync();
        var person = await CreateAsync(host, new JsonObject
        {
            ["type"] = "person", ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = "Nora", ["bio"] = "Skriver en" },
        });
        await PublishAsync(host, person);
        var home = await CreateAsync(host, new JsonObject
        {
            ["type"] = "gallery", ["site"] = "chainhosts", ["locale"] = "en", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Hjem en" },
        });
        await PublishAsync(host, home);
        await AddLocaleAsync(host, home, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem nb" });
        var target = await CreateAsync(host, new JsonObject
        {
            ["type"] = "gallery", ["site"] = "chainhosts", ["parent"] = home, ["locale"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "target", ["heading"] = "Target en" },
        });
        await PublishAsync(host, target);
        var source = await CreateAsync(host, new JsonObject
        {
            ["type"] = "essay", ["site"] = "chainhosts", ["parent"] = home, ["locale"] = "nb",
            ["fields"] = new JsonObject
            {
                ["slug"] = "source", ["heading"] = "Kilde nb", ["kind"] = "guide", ["publishedOn"] = "2027-01-01",
                ["author"] = new JsonObject { ["id"] = person },
                ["more"] = new JsonObject { ["kind"] = "internal", ["ref"] = target },
            },
        });
        await PublishAsync(host, source);
        // Read in nn: the target is live in en only, found through the reading chain; it has no route on nn's host, so
        // its own canonical URL and locale follow.
        var resolved = (await host.Query.GetJson("sites/chainhosts/resolve?path=/source&locale=nn")).Expect(HttpStatusCode.OK).Json;
        var fields = resolved["entry"]!["fields"]!;
        Stub(fields["more"]!["ref"]!["sys"], "Target en", "/target", "en");
        Assert.Equal(("/target", "en"), ((string?)fields["more"]!["url"], (string?)fields["more"]!["locale"]));
        // The ancestor's URL on nn's host comes from its own document in the reading chain (nb's fallback route).
        var crumb = Assert.Single(resolved["breadcrumbs"]!.AsArray());
        Assert.Equal(("Hjem nb", "/", "nn"), ((string?)crumb!["sys"]!["title"], (string?)crumb["sys"]!["url"], (string?)crumb["sys"]!["locale"]));
    }
}
