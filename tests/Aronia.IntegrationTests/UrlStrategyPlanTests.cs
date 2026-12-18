using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A site's URL strategy changed by a schema plan (docs/spec/04-schema.md#applying-plans): every page moves to its URL under
/// the new one, live or drafted, whatever its route hangs off, and the old URLs lead there.
/// </summary>
public sealed class UrlStrategyPlanTests
{
    private static Action<JsonObject> Strategy(string strategy, string locales) => m =>
    {
        var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
        site["urlStrategy"] = strategy;
        site["locales"] = new JsonArray([.. locales.Split(',').Select(l => (JsonNode)l)]);
    };

    private static string Prefix(string strategy, string locale) => strategy switch
    {
        "localePrefix" => "/" + locale,
        "localePrefixExceptDefault" when locale != "en" => "/" + locale,
        _ => "",
    };

    /// <summary>A path under one strategy as it is under another.</summary>
    private static string Moved(string path, string locale, string from, string to)
    {
        Assert.StartsWith(Prefix(from, locale), path, StringComparison.Ordinal);
        var rest = path[Prefix(from, locale).Length..];
        var moved = Prefix(to, locale) + (rest == "/" ? "" : rest);
        return moved.Length == 0 ? "/" : moved;
    }

    private static async Task<List<string[]>> RowsAsync(AroniaTestHost host, string sql)
    {
        var rows = new List<string[]>();
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : reader.GetString(i))]);
        }
        return rows;
    }

    /// <summary>Every route that is a place (pages, mounts and reference prefixes), in published state and in each layer: what it is, its locale, its path.</summary>
    private static async Task<List<(string What, string Locale, string Path)>> RoutesAsync(AroniaTestHost host)
    {
        var published = await RowsAsync(host,
            "SELECT r.kind, CAST(r.entry_id AS text), coalesce(r.anchor_key, a.anchor_key), r.locale, CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END " +
            "FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.site_id = 'docs' AND r.kind IN ('canonical', 'mount', 'anchor')");
        var drafted = await RowsAsync(host,
            "SELECT CAST(layer_id AS text), kind, CAST(entry_id AS text), CAST(derived_from AS text), anchor_key, locale, path FROM aronia.draft_routes WHERE site_id = 'docs'");
        return [.. published.Concat(drafted).Select(r => (string.Join(' ', r[..^2]), r[^2], r[^1])).Order()];
    }

    private static async Task SeedAsync(AroniaTestHost host, string[] locales)
    {
        async Task<string> Create(JsonObject body, string slug, bool publish, string? changeset = null)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
            foreach (var locale in locales.Skip(1).Where(_ => (string?)body["type"] is "story" or "category"))
            {
                var fields = new JsonObject { ["slug"] = slug + "-" + locale, [(string?)body["type"] == "story" ? "heading" : "name"] = slug };
                var variant = new JsonObject { ["locale"] = locale, ["fields"] = fields };
                (await host.Authoring.PostJson($"entries/{id}/locales", changeset is null ? variant : variant.With("changeset", changeset))).Expect(HttpStatusCode.Created);
            }
            if (publish)
            {
                await Routes.PublishAsync(host, id, (string?)body["type"] is "product" ? null : new JsonObject { ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]) });
            }
            return id;
        }
        static JsonObject Product(string slug, string category) =>
            new() { ["type"] = "product", ["site"] = "docs", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };
        static JsonObject Category(string slug) => new() { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } };

        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.PageAsync(host, "deep", news, "docs");
        var other = await Routes.PageAsync(host, "other", root, "docs");
        var settings = await Routes.SettingsAsync(host, news, "docs");
        var bikes = await Create(Category("bikes"), "bikes", publish: true);
        await Create(Routes.Story("told", site: "docs"), "told", publish: true);
        await Create(Product("roadster", bikes), "roadster", publish: true);

        var changeset = await Cs.CreateAsync(host);
        foreach (var layer in new[] { null, changeset })
        {
            var name = layer is null ? "shared" : "layered";
            await Create(Routes.Story(name, site: "docs"), name, publish: false, layer);
            await Create(Product(name, bikes), name, publish: false, layer);
            await Create(Entries.LandingPage(name, name, "docs", news), name, publish: false, layer);
        }
        // The changeset moves the category's products, and mounts stories under a page it renames.
        (await Cs.PatchAsync(host, bikes, changeset, new JsonObject { ["slug"] = "cycles" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, settings, changeset, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, other, "renamed", changeset)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, news, "latest", changeset)).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("localePrefix", "localePrefixExceptDefault", "en,nb")]
    [InlineData("localePrefix", "hostPerLocale", "en,nb")]
    [InlineData("localePrefixExceptDefault", "localePrefix", "en,nb")]
    [InlineData("localePrefixExceptDefault", "hostPerLocale", "en,nb")]
    [InlineData("hostPerLocale", "localePrefix", "en,nb")]
    [InlineData("hostPerLocale", "localePrefixExceptDefault", "en,nb")]
    [InlineData("singleLocale", "localePrefix", "en")]
    [InlineData("localePrefix", "singleLocale", "en")]
    public async Task Every_page_moves_to_its_url_under_the_new_strategy(string from, string to, string locales)
    {
        EditedModel.Use(Strategy(from, locales));
        await using var older = await EditedModel.StartAsync();
        await SeedAsync(older, locales.Split(','));
        var before = await RoutesAsync(older);

        EditedModel.Use(Strategy(to, locales));
        await using var host = await older.RestartAsync();

        var (expected, after) = (before.Select(r => r with { Path = Moved(r.Path, r.Locale, from, to) }).ToList(), await RoutesAsync(host));
        Assert.True(expected.Order().SequenceEqual(after), "missing:\n" + string.Join('\n', expected.Except(after)) + "\nunexpected:\n" + string.Join('\n', after.Except(expected)));
        foreach (var (what, locale, old) in before.Where(r => r.What.StartsWith("canonical ", StringComparison.Ordinal)))
        {
            var (entry, path) = (what.Split(' ')[1], Moved(old, locale, from, to));
            var at = (await host.Query.GetJson($"sites/docs/resolve?locale={locale}&path={Uri.EscapeDataString(path)}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal((path, "entry", entry), (path, (string?)at["kind"], (string?)at["entry"]?["id"]));
            if (old != path)
            {
                var redirect = (await host.Query.GetJson($"sites/docs/resolve?locale={locale}&path={Uri.EscapeDataString(old)}")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal((old, "redirect", path), (old, (string?)redirect["kind"], (string?)redirect["location"]));
            }
        }
    }
}
