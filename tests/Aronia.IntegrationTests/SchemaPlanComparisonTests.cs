using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Several kinds of change in one schema plan against the same changes one plan at a time, in a random order, over the same
/// content: the documents, the drafts and draft documents in every layer, the reference index and the routes end up the
/// same, and every URL from before leads to the same page. <c>ARONIA_PROPERTY_ITERATIONS</c> runs more of them, and
/// <c>ARONIA_PROPERTY_SEED</c> replays one (a number, as a failure prints it).
/// </summary>
public sealed partial class SchemaPlanComparisonTests
{
    /// <summary>The changes, in the order the model is edited (a field before the type that has it is renamed).</summary>
    private static readonly (string Name, Action<JsonObject> Edit)[] Changes =
    [
        ("member", _ => { }), // in the model already (Level)
        ("title", m => SchemaPlanTests.Type(m, "landingPage")["titleField"] = "summary"),
        ("mount", m => EditedModel.RenameField(m, "settings", "newsPage", "storiesPage")),
        ("settings", m => EditedModel.RenameType(m, "settings", "website")),
        ("heading", m => EditedModel.RenameField(m, "story", "heading", "headline")),
        ("storyRoute", m => Tokens(m, "story").RemoveAt(1)),
        ("story", m => EditedModel.RenameType(m, "story", "dispatch")),
        ("productRoute", m => Tokens(m, "product")[0] = "literal:shop"),
        ("hero", m => EditedModel.RenameType(m, "hero", "banner")),
        ("note", m => EditedModel.RenameType(m, "note", "memo")),
        ("authors", m => SchemaPlanTests.Type(m, "author")["visibility"] = new JsonArray("staff")),
        ("notes", m => SchemaPlanTests.Type(m, m["types"]!.AsArray().Any(t => (string?)t!["key"] == "memo") ? "memo" : "note")["visibility"] = new JsonArray("members")),
        ("fallback", m => Site(m)["fallbackRouting"] = "redirect"),
        ("strategy", m => (Site(m)["urlStrategy"], Site(m, "main")["urlStrategy"]) = ("localePrefixExceptDefault", "localePrefix")),
        ("locale", m => Site(m)["locales"]!.AsArray().Add("de")),
        ("default", m => Locales(Site(m), ["nb", .. Site(m)["locales"]!.AsArray().Select(l => (string)l!).Where(l => l != "nb")])),
    ];

    private static void Locales(JsonObject site, string[] locales) =>
        (site["locales"], site["defaultLocale"]) = (new JsonArray([.. locales.Select(l => (JsonNode)l)]), locales[0]);

    private static JsonArray Tokens(JsonObject m, string type) => SchemaPlanTests.Type(m, type)["route"]!["tokens"]!.AsArray();

    private static JsonObject Site(JsonObject m, string id = "docs") => (JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == id)!;

    /// <summary>A product has a level, which is in its URL; <c>info</c> is renamed to <c>advice</c>.</summary>
    private static void Level(JsonObject m, bool renamed)
    {
        var level = new JsonObject { ["name"] = "Level", ["values"] = new JsonArray(renamed ? "advice" : "info", "warning") };
        if (renamed)
        {
            level["renamedFrom"] = new JsonObject { ["advice"] = new JsonArray("info") };
        }
        m["enums"]!.AsArray().Insert(0, level);
        SchemaPlanTests.Type(m, "product")["fields"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "level", ["kind"] = "enum", ["format"] = null, ["required"] = true, ["nullable"] = false, ["localized"] = false,
            ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["enum"] = "Level",
        });
        Tokens(m, "product").Insert(2, "field:level");
    }

    private static Action<JsonObject> Model(IReadOnlySet<string> changes) => m =>
    {
        Level(m, changes.Contains("member"));
        foreach (var (_, edit) in Changes.Where(c => changes.Contains(c.Name)))
        {
            edit(m);
        }
    };

    /// <summary>The same content in every host: pages, mounted and prefixed pages, shared entries, drafts in the shared draft and in a changeset. Returns names by id.</summary>
    private static async Task<Dictionary<string, string>> SeedAsync(AroniaTestHost host)
    {
        var names = new Dictionary<string, string>();
        async Task<string> Publish(string name, JsonObject body)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await Entries.CreateAndPublishAsync(host, body);
            names[id] = name;
            return id;
        }
        async Task<string> Create(string name, JsonObject body, string? changeset = null)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
            names[id] = name;
            return id;
        }
        async Task Draft(string id, string? changeset, JsonObject set, string? locale = null) =>
            (await Cs.PatchAsync(host, id, changeset, set, locale)).Expect(HttpStatusCode.OK);
        static JsonObject Landing(string slug, string? parent) => Entries.LandingPage(slug, "Heading " + slug, "main", parent,
            new JsonObject { ["summary"] = "Summary " + slug, ["content"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(Embedded(slug)) } });
        static JsonObject Embedded(string key) => new() { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = "Hero " + key } } };
        static JsonObject Hero(string key) => new() { ["type"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = "Hero " + key } };

        var root = await Publish("home", Landing("home", null));
        var news = await Publish("news", Landing("news", root));
        var other = await Publish("other", Landing("other", root));
        var below = await Publish("below", Landing("below", other));
        var settings = await Publish("settings", new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news } });
        var story = await Publish("story", Routes.Story("told"));
        await Publish("untouched", Routes.Story("untouched"));
        var bikes = await Publish("bikes", new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        JsonObject Product(string slug) => new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = bikes, ["level"] = "info" } };
        var product = await Publish("product", Product("roadster"));
        var author = await Publish("author", Entries.Author("Kari"));
        var docs = await Publish("docs", Entries.Article("home", "Docs", author));
        var article = await Publish("article", Entries.Article("guide", "Guide", author, docs, extra: new JsonObject { ["sections"] = new JsonArray(Hero("a")) }));
        var note = await Publish("note", new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "A note", ["sections"] = new JsonArray(Hero("n")) } });

        var changeset = await Cs.CreateAsync(host);
        names[changeset] = "changeset";
        foreach (var layer in new[] { null, changeset })
        {
            var suffix = layer is null ? "shared" : "layered";
            await Draft(news, layer, new JsonObject { ["summary"] = suffix });
            await Draft(story, layer, new JsonObject { ["heading"] = suffix });
            await Draft(product, layer, new JsonObject { ["name"] = suffix });
            await Draft(article, layer, new JsonObject { ["heading"] = suffix }, "en");
            await Draft(note, layer, new JsonObject { ["sections"] = new JsonArray(Hero("n"), Hero(suffix)) });
            await Create("story " + suffix, Routes.Story(suffix), layer);
            await Create("product " + suffix, Product(suffix), layer);
            await Create("page " + suffix, Landing(suffix, below), layer);
            await Create("article " + suffix, Entries.Article(suffix, suffix, author, docs), layer);
        }
        // The changeset mounts stories under another page, which it moves, and moves the category's products.
        await Draft(settings, changeset, new JsonObject { ["newsPage"] = other });
        await Draft(other, changeset, new JsonObject { ["slug"] = "moved" });
        await Draft(bikes, changeset, new JsonObject { ["slug"] = "cycles" }, "en");
        return names;
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Ids();

    /// <summary>Everything compared, a line each, with entries named instead of their ids.</summary>
    private static async Task<List<string>> DumpAsync(AroniaTestHost host, Dictionary<string, string> names)
    {
        var lines = new List<string>();
        await using var connection = await TestDb.OpenAsync(host);
        foreach (var (table, sql) in new[]
        {
            ("document", "SELECT CAST(entry_id AS text), site_id, locale, type, visibility, CAST(doc AS text) FROM aronia.published_documents"),
            ("draft document", "SELECT CAST(layer_id AS text), CAST(entry_id AS text), site_id, locale, type, visibility, CAST(doc AS text) FROM aronia.draft_documents"),
            ("draft", "SELECT CAST(changeset_id AS text), CAST(entry_id AS text), locale, CAST(data AS text) FROM aronia.drafts"),
            ("reference", "SELECT CAST(from_changeset_id AS text), CAST(from_entry_id AS text), from_locale, field_path, CAST(to_entry_id AS text), CAST(CASE WHEN draft THEN 1 ELSE 0 END AS text), CAST(CASE WHEN published THEN 1 ELSE 0 END AS text) " +
                "FROM aronia.reference_index WHERE draft OR published"),
            ("route", "SELECT CAST(r.entry_id AS text), r.site_id, r.locale, r.kind, coalesce(r.anchor_key, a.anchor_key), a.path, r.path, CAST(r.status AS text) FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id " +
                "WHERE r.kind IN ('canonical', 'fallback', 'mount', 'anchor')"),
            ("draft route", "SELECT CAST(layer_id AS text), CAST(entry_id AS text), CAST(derived_from AS text), site_id, locale, kind, anchor_key, path FROM aronia.draft_routes"),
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
        // A mount whose setting a plan renames leaves its row behind under the earlier key, which nothing reads and which later plans don't keep up.
        var mounts = JsonNode.Parse(EditedModel.Model.ManifestJson)!["types"]!.AsArray().SelectMany(t => t!["route"]?["tokens"] as JsonArray ?? []).Select(t => (string)t!)
            .Where(t => t.StartsWith("mount:", StringComparison.Ordinal)).Select(t => $"| mount | mount:{t["mount:".Length..].Replace(':', '.')} |").ToList();
        return [.. lines.Where(l => !l.Contains("| mount | mount:", StringComparison.Ordinal) || mounts.Any(l.Contains)).Order(StringComparer.Ordinal)];

        static string Canonical(string text) => text.StartsWith('{') ? Sorted(JsonNode.Parse(text))!.ToJsonString() : text;
        static JsonNode? Sorted(JsonNode? node) => node switch
        {
            JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Sorted)]),
            _ => node?.DeepClone(),
        };
    }

    /// <summary>Where each URL from before leads, through its redirects.</summary>
    private static async Task<List<string>> FollowAsync(AroniaTestHost host, Dictionary<string, string> names, IEnumerable<(string Site, string Path)> urls)
    {
        var lines = new List<string>();
        foreach (var (site, url) in urls)
        {
            var at = url;
            string? entry = null;
            for (var hops = 0; hops < 5 && entry is null; hops++)
            {
                var reply = await Routes.ResolveAsync(host, at, site);
                if (reply.Status != HttpStatusCode.OK)
                {
                    break;
                }
                entry = (string?)reply.Json["entry"]?["id"];
                at = (string?)reply.Json["location"] ?? at;
            }
            Assert.True(entry is not null, $"{url} in {site} leads nowhere ({at})");
            lines.Add($"{site} {url} -> {at} {names[entry!]}");
        }
        return lines;
    }

    private static async Task<List<(string Site, string Path)>> UrlsAsync(AroniaTestHost host)
    {
        var urls = new List<(string, string)>();
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT r.site_id, CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical' ORDER BY 1, 2");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            urls.Add((reader.GetString(0), reader.GetString(1)));
        }
        return urls;
    }

    private static async Task<(List<string> Content, List<string> Urls)> RunAsync(IEnumerable<IReadOnlySet<string>> plans)
    {
        EditedModel.Use(Model(new HashSet<string>()));
        var host = await EditedModel.StartAsync();
        try
        {
            var names = await SeedAsync(host);
            var urls = await UrlsAsync(host);
            foreach (var plan in plans)
            {
                EditedModel.Use(Model(plan));
                var older = host;
                host = await older.RestartAsync();
                await older.DisposeAsync();
            }
            return (await DumpAsync(host, names), await FollowAsync(host, names, urls));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Changes_in_one_plan_give_what_they_give_one_plan_at_a_time()
    {
        var replay = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var given) ? given : (int?)null;
        var iterations = replay is not null ? 1 : int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(3, n / 10) : 3;
        for (var i = 0; i < iterations; i++)
        {
            var seed = replay ?? Random.Shared.Next();
            var random = new Random(seed);
            var order = Changes.Select(c => c.Name).ToArray();
            random.Shuffle(order);
            order = order[..random.Next(2, 7)];
            var description = $"seed {seed}: {string.Join(", ", order)}";
            try
            {
                var together = await RunAsync([order.ToHashSet()]);
                var apart = await RunAsync(order.Select((_, at) => (IReadOnlySet<string>)order[..(at + 1)].ToHashSet()));
                var differences = together.Content.Except(apart.Content).Select(l => "together  " + l)
                    .Concat(apart.Content.Except(together.Content).Select(l => "apart     " + l))
                    .Concat(together.Urls.Except(apart.Urls).Select(l => "together  " + l)).Concat(apart.Urls.Except(together.Urls).Select(l => "apart     " + l)).ToList();
                Assert.True(differences.Count == 0, string.Join("\n", differences.Take(30)));
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"{description} (ARONIA_PROPERTY_SEED replays it)\n{e.Message}", e);
            }
        }
    }
}
