using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A site's locales changed by a schema plan (docs/spec/04-schema.md#applying-plans): a new default locale, or a locale
/// added, gives the routes a fresh site with the same model and content has, published and drafted, and every URL from
/// before leads to the same entry.
/// </summary>
public sealed partial class SiteLocalePlanTests
{
    private static Action<JsonObject> Locales(string locales) => m =>
    {
        var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
        var list = locales.Split(',');
        site["urlStrategy"] = "localePrefixExceptDefault";
        site["fallbackRouting"] = "canonical";
        site["locales"] = new JsonArray([.. list.Select(l => (JsonNode)l)]);
        site["defaultLocale"] = list[0];
    };

    /// <summary>The same content in every host, with explicit locales: pages, stories in en and nb or in en alone below a mount, drafts in the shared draft and in a changeset.</summary>
    private static async Task<Dictionary<string, string>> SeedAsync(AroniaTestHost host)
    {
        var names = new Dictionary<string, string>();
        async Task<string> Create(string name, JsonObject body, string? nb, bool publish, string? changeset = null)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
            names[id] = name;
            if (nb is not null)
            {
                var variant = new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = nb, ["heading"] = name + " nb" } };
                (await host.Authoring.PostJson($"entries/{id}/locales", changeset is null ? variant : variant.With("changeset", changeset))).Expect(HttpStatusCode.Created);
            }
            if (publish)
            {
                await Routes.PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray([.. new[] { "en", nb is null ? null : "nb" }.OfType<string>().Select(l => (JsonNode)l)]) });
            }
            return id;
        }

        static JsonObject Page(string slug, string? parent) => Entries.LandingPage(slug, "Heading " + slug, "docs", parent).With("locale", "en");
        var home = await Create("home", Page("home", null), null, publish: true);
        var guide = await Create("guide", Page("guide", home), null, publish: true);
        await Create("deep", Page("deep", guide), null, publish: true);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "docs", ["locale"] = "en", ["fields"] = new JsonObject { ["newsPage"] = guide } });
        names[settings] = "settings";
        var told = await Create("told", Routes.Story("told", site: "docs", locale: "en"), "fortalt", publish: true);
        await Create("only", Routes.Story("only", site: "docs", locale: "en"), null, publish: true);

        var changeset = await Cs.CreateAsync(host);
        names[changeset] = "changeset";
        await Create("shared", Page("shared", guide), null, publish: false);
        await Create("layered", Page("layered", guide), null, publish: false, changeset);
        await Create("drafted", Routes.Story("drafted", site: "docs", locale: "en"), "utkast", publish: false, changeset);
        (await Routes.SlugAsync(host, guide, "manual", changeset)).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, told, changeset, new JsonObject { ["slug"] = "sagt" }, "nb")).Expect(HttpStatusCode.OK);
        return names;
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Ids();

    /// <summary>The documents and the routes that are places (not redirects), published and drafted, with entries named.</summary>
    private static async Task<List<string>> RoutesAsync(AroniaTestHost host, Dictionary<string, string> names)
    {
        var lines = new List<string>();
        await using var connection = await TestDb.OpenAsync(host);
        foreach (var (table, sql) in new[]
        {
            ("document", "SELECT CAST(entry_id AS text), coalesce(site_id, '-'), locale, type, CAST(doc AS text) FROM aronia.published_documents"),
            ("draft document", "SELECT CAST(layer_id AS text), CAST(entry_id AS text), coalesce(site_id, '-'), locale, type, CAST(doc AS text) FROM aronia.draft_documents"),
            ("route", "SELECT CAST(r.entry_id AS text), r.locale, r.kind, coalesce(r.anchor_key, a.anchor_key), CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END, CAST(r.status AS text) " +
                "FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.site_id = 'docs' AND r.kind IN ('canonical', 'fallback', 'mount', 'anchor')"),
            ("draft route", "SELECT CAST(layer_id AS text), CAST(entry_id AS text), CAST(derived_from AS text), locale, kind, anchor_key, path FROM aronia.draft_routes WHERE site_id = 'docs'"),
        })
        {
            await using var command = connection.Command(sql);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var cells = Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "-" : Canonical(reader.GetString(i)));
                lines.Add(table + ": " + Ids().Replace(string.Join(" | ", cells), m => names.GetValueOrDefault(m.Value, "#")));
            }
        }
        return [.. lines.Order(StringComparer.Ordinal)];

        static string Canonical(string text) => text.StartsWith('{') ? Sorted(JsonNode.Parse(text))!.ToJsonString() : text;
        static JsonNode? Sorted(JsonNode? node) => node switch
        {
            // When the plan ran, not what the content is.
            JsonObject o => new JsonObject(o.Where(p => !p.Key.EndsWith("At", StringComparison.Ordinal)).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Sorted)]),
            _ => node?.DeepClone(),
        };
    }

    /// <summary>The canonical URLs with the entry each one is for.</summary>
    private static async Task<List<(string Path, string Entry)>> UrlsAsync(AroniaTestHost host)
    {
        var urls = new List<(string, string)>();
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END, CAST(r.entry_id AS text) FROM aronia.routes r " +
            "LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.site_id = 'docs' AND r.kind = 'canonical' ORDER BY 1");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            urls.Add((reader.GetString(0), reader.GetString(1)));
        }
        return urls;
    }

    [Theory]
    [InlineData("en,nb", "nb,en")]
    [InlineData("en,nb", "en,nb,de")]
    [InlineData("en,nb", "de,en,nb")]
    public async Task A_plan_that_changes_the_locales_gives_the_routes_of_a_fresh_site(string from, string to)
    {
        EditedModel.Use(Locales(to));
        Dictionary<string, string> names;
        List<string> expected;
        await using (var fresh = await EditedModel.StartAsync())
        {
            names = await SeedAsync(fresh);
            expected = await RoutesAsync(fresh, names);
        }

        EditedModel.Use(Locales(from));
        await using var older = await EditedModel.StartAsync();
        names = await SeedAsync(older);
        var before = await UrlsAsync(older);
        EditedModel.Use(Locales(to));
        await using var host = await older.RestartAsync();

        var after = await RoutesAsync(host, names);
        Assert.True(expected.SequenceEqual(after), "missing:\n" + string.Join('\n', expected.Except(after)) + "\nunexpected:\n" + string.Join('\n', after.Except(expected)));
        foreach (var (path, entry) in before)
        {
            var at = path;
            string? found = null;
            for (var hops = 0; hops < 5 && found is null; hops++)
            {
                var reply = (await Routes.ResolveAsync(host, at, "docs")).Expect(HttpStatusCode.OK).Json;
                found = (string?)reply["entry"]?["id"];
                at = (string?)reply["location"] ?? at;
            }
            Assert.True(found == entry, $"{path} leads to {(found is null ? "nothing" : names.GetValueOrDefault(found, found))} at {at}, not {names[entry]}");
        }
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, "docs", "/missing", "/old/setup", "/gone", "/both")).Differences);

        // A page below a live one publishes without naming locales, as on a fresh site.
        var guide = names.Single(n => n.Value == "guide").Key;
        var child = await Entries.CreateAsync(host, Entries.LandingPage("later", "Later", "docs", guide).With("locale", "en"));
        await Routes.PublishAsync(host, child);
    }

    /// <summary>
    /// A path without a locale that matches nothing in its own locale takes another locale's redirect at a path in its own
    /// space (what that locale had there before the site's default locale changed), but never its prefix redirect at the root.
    /// </summary>
    [Fact]
    public async Task Another_locales_redirects_answer_a_miss_only_below_the_root()
    {
        EditedModel.Use(Locales("en,nb"));
        await using var host = await EditedModel.StartAsync();
        var names = await SeedAsync(host);
        var home = names.Single(n => n.Value == "home").Key;
        async Task RedirectAsync(string path, string location) => await Database.ExecuteAsync(host,
            "INSERT INTO aronia.routes (id, site_id, locale, path, entry_id, kind, status, created_at, location) " +
            "SELECT $1::uuid, site_id, 'nb', $2, entry_id, 'prefixRedirect', 301, created_at, $3 FROM aronia.routes WHERE entry_id = $4::uuid AND locale = 'en' AND kind = 'canonical'",
            Guid.CreateVersion7().ToString(), path, location, home);
        await RedirectAsync("/", "/nb");
        await RedirectAsync("/old", "/nb/guide");

        (await Routes.ResolveAsync(host, "/missing", "docs")).Expect(HttpStatusCode.NotFound);
        var moved = (await Routes.ResolveAsync(host, "/old/setup", "docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/nb/guide/setup", (string?)moved["location"]);
        Assert.Equal("nb", (string?)moved["locale"]);
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, "docs", "/missing", "/old/setup", "/gone", "/both")).Differences);
    }

    /// <summary>
    /// A miss takes another locale's exact redirect at its path too, and when several locales have one there, the first of
    /// them in the site's order wins, whichever was written first.
    /// </summary>
    [Theory]
    [InlineData("en,nb,de", "nb")]
    [InlineData("en,de,nb", "de")]
    public async Task Another_locales_exact_redirect_answers_a_miss_and_the_first_locale_wins(string locales, string winner)
    {
        EditedModel.Use(Locales(locales));
        await using var host = await EditedModel.StartAsync();
        var names = await SeedAsync(host);
        var home = names.Single(n => n.Value == "home").Key;
        async Task RedirectAsync(string locale, string path, string location) => await Database.ExecuteAsync(host,
            "INSERT INTO aronia.routes (id, site_id, locale, path, entry_id, kind, status, created_at, location) " +
            "SELECT $1::uuid, site_id, $2, $3, entry_id, 'redirect', 301, created_at, $4 FROM aronia.routes WHERE entry_id = $5::uuid AND locale = 'en' AND kind = 'canonical'",
            Guid.CreateVersion7().ToString(), locale, path, location, home);
        await RedirectAsync("nb", "/gone", "/nb/guide");
        await RedirectAsync("de", "/both", "/de/guide");
        await RedirectAsync("nb", "/both", "/nb/guide");

        var gone = (await Routes.ResolveAsync(host, "/gone", "docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/nb/guide", (string?)gone["location"]);
        Assert.Equal("nb", (string?)gone["locale"]);
        var both = (await Routes.ResolveAsync(host, "/both", "docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal($"/{winner}/guide", (string?)both["location"]);
        Assert.Equal(winner, (string?)both["locale"]);
        Assert.Empty((await LeadsSomewhere.CompareAsync(host, "docs", "/missing", "/old/setup", "/gone", "/both")).Differences);
    }

    /// <summary>
    /// A database from before layers kept the routes their own mount gives the published pages below it: any plan that reroutes
    /// derives them, though the layer's mount itself doesn't move. This one reroutes products only, so nothing republishes the
    /// stories below the mount.
    /// </summary>
    [Fact]
    public async Task A_plan_that_reroutes_repairs_the_routes_below_a_layers_mount()
    {
        EditedModel.Use(Locales("en,nb"));
        await using var older = await EditedModel.StartAsync();
        var names = await SeedAsync(older);
        var expected = await RoutesAsync(older, names);
        var settings = names.Single(n => n.Value == "settings").Key;
        const string Derived = "SELECT count(*) FROM aronia.draft_routes WHERE derived_from = $1::uuid";
        Assert.True(await Database.ScalarAsync(older, Derived, settings) > 0);
        await Database.ExecuteAsync(older, "DELETE FROM aronia.draft_routes WHERE derived_from = $1::uuid", settings);

        EditedModel.Use(m =>
        {
            Locales("en,nb")(m);
            SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("literal:items", "ref:category:slug", "slug");
        });
        await using var host = await older.RestartAsync();
        Assert.True(await Database.ScalarAsync(host, Derived, settings) > 0);
        var after = await RoutesAsync(host, names);
        Assert.True(expected.SequenceEqual(after), "missing:\n" + string.Join('\n', expected.Except(after)) + "\nunexpected:\n" + string.Join('\n', after.Except(expected)));
    }
}
