using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>A change to where products and stories are, made in a changeset with the step's other changes.</summary>
public abstract record UrlCommand;

/// <summary>Moves a reference prefix: everything below the category.</summary>
public sealed record RenameCategory(int Category, int Slug) : UrlCommand;

/// <summary>Renames the stories' mount page, which is beside the category prefixes and may take their paths.</summary>
public sealed record RenameMountPage(int Slug) : UrlCommand;

/// <summary>Changes a product's or story's path below its prefix.</summary>
public sealed record RenameItem(int Item, int Slug) : UrlCommand;

/// <summary>Moves a product below another prefix (nothing for a story).</summary>
public sealed record Recategorize(int Item, int Category) : UrlCommand;

/// <summary>Takes a product or story down.</summary>
public sealed record TakeDown(int Item) : UrlCommand;

/// <summary>Publishes one again.</summary>
public sealed record PutBack(int Item) : UrlCommand;

/// <summary>Publishes a new product.</summary>
public sealed record AddProduct(int Category, int Slug) : UrlCommand;

/// <summary>Publishes a new category, whose prefix may be one another category left.</summary>
public sealed record AddCategory(int Slug) : UrlCommand;

/// <summary>
/// Every URL that was ever a page's leads to the page that had it last, wherever that is now, or says it is gone; and the
/// preview of a changeset leads there before it is published. The programs move category prefixes and a mount over a small
/// pool of paths, among renames and moves of the pages below them: leaving, taking, swapping and returning to a path all
/// happen (#201, #278). <see cref="RouteProperties"/> checks that redirects lead somewhere, not where to.
/// </summary>
public sealed class UrlHistoryProperties
{
    private static readonly string[] Prefixes = ["x", "y", "z", "w"];
    private static readonly string[] Slugs = ["a", "b", "c"];

    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(5, n / 2) : 20;

    private static readonly Gen<UrlCommand> Command = Gen.Frequency(
        (8, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 3], (c, s) => (UrlCommand)new RenameCategory(c, s))),
        (3, Gen.Int[0, 3].Select(s => (UrlCommand)new RenameMountPage(s))),
        (3, Gen.Select(Gen.Int[0, 9], Gen.Int[0, 2], (i, s) => (UrlCommand)new RenameItem(i, s))),
        (2, Gen.Select(Gen.Int[0, 9], Gen.Int[0, 5], (i, c) => (UrlCommand)new Recategorize(i, c))),
        (1, Gen.Int[0, 9].Select(i => (UrlCommand)new TakeDown(i))),
        (1, Gen.Int[0, 9].Select(i => (UrlCommand)new PutBack(i))),
        (2, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 2], (c, s) => (UrlCommand)new AddProduct(c, s))),
        (1, Gen.Int[0, 3].Select(s => (UrlCommand)new AddCategory(s))));

    private static readonly Gen<UrlCommand[][]> Program =
        Gen.Frequency((3, Command.Array[1, 1]), (2, Command.Array[2, 4])).Array[2, 14];

    [Fact]
    public async Task Every_url_leads_to_the_page_that_had_it_last()
    {
        await Program.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                await new Runner(host).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((step, i) => $"{i}: {string.Join("; ", step.Select(c => c.ToString()))}")));
    }

    private sealed class Runner(AroniaTestHost host)
    {
        private readonly List<string> _categories = [];
        private readonly List<(string Id, bool Story)> _items = [];
        private readonly Dictionary<string, string> _lastAt = new(StringComparer.Ordinal);
        private string _mount = "";

        public async Task RunAsync(UrlCommand[][] program)
        {
            var home = await PublishedAsync(Page("home", null));
            var products = await PublishedAsync(Page("products", home));
            _mount = await PublishedAsync(Page("news", products));
            await PublishedAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = _mount } });
            foreach (var slug in Prefixes[..3])
            {
                _categories.Add(await PublishedAsync(Category(slug)));
            }
            _items.Add((await PublishedAsync(Product("a", _categories[0])), false));
            _items.Add((await PublishedAsync(Product("b", _categories[0])), false));
            _items.Add((await PublishedAsync(Product("a", _categories[1])), false));
            _items.Add((await PublishedAsync(Product("c", _categories[2])), false));
            _items.Add((await PublishedAsync(new JsonObject
            {
                ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "a", ["heading"] = "a", ["publishedOn"] = "2027-03-01" },
            }), true));
            await CheckAsync("At the start", null);
            for (var step = 0; step < program.Length; step++)
            {
                await StepAsync(program[step], $"After step {step} ({string.Join("; ", program[step].Select(c => c.ToString()))})");
            }
        }

        private async Task StepAsync(UrlCommand[] commands, string when)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            var changeset = (string)(await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Step" })).Json!["id"]!;
            var (categories, items) = (_categories.Count, _items.Count);
            foreach (var command in commands)
            {
                await ExecuteAsync(command, changeset);
            }
            // What the changeset's preview says of every URL so far.
            var token = await SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(changeset) });
            Expect(token.Status == HttpStatusCode.Created, $"{when}: no preview token: {token.Json}");
            var previewed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var url in _lastAt.Keys)
            {
                previewed[url] = await FollowAsync(url, (string)token.Json!["secret"]!);
            }
            var published = await SendAsync(HttpMethod.Post, $"changesets/{changeset}/publish", new JsonObject());
            if (published.Status != HttpStatusCode.OK)
            {
                // Two prefixes or pages on one path, or nothing to publish.
                Expect((int)published.Status is 409 or 422 or 400, $"{when}: publishing answered {(int)published.Status}: {published.Json}");
                await SendAsync(HttpMethod.Post, $"changesets/{changeset}/abandon", new JsonObject());
                _categories.RemoveRange(categories, _categories.Count - categories);
                _items.RemoveRange(items, _items.Count - items);
                previewed.Clear();
            }
            await CheckAsync(when, previewed);
        }

        private async Task ExecuteAsync(UrlCommand command, string changeset)
        {
            switch (command)
            {
                case RenameCategory(var category, var slug):
                    await SetAsync(_categories[category % _categories.Count], changeset, "slug", Prefixes[slug], "en");
                    break;
                case RenameMountPage(var slug):
                    await SetAsync(_mount, changeset, "slug", Prefixes[slug]);
                    break;
                case RenameItem(var item, var slug):
                    await SetAsync(_items[item % _items.Count].Id, changeset, "slug", Slugs[slug]);
                    break;
                case Recategorize(var item, var category) when !_items[item % _items.Count].Story:
                    await SetAsync(_items[item % _items.Count].Id, changeset, "category", _categories[category % _categories.Count]);
                    break;
                case TakeDown(var item):
                    await SendAsync(HttpMethod.Post, $"entries/{_items[item % _items.Count].Id}/unpublish", new JsonObject { ["changeset"] = changeset });
                    break;
                case PutBack(var item):
                    // A draft of its own, so that the changeset publishes it.
                    var id = _items[item % _items.Count];
                    await SetAsync(id.Id, changeset, id.Story ? "heading" : "name", $"again {Guid.NewGuid():N}");
                    break;
                case AddProduct(var category, var slug):
                    if (await CreateAsync(Product(Slugs[slug], _categories[category % _categories.Count]), changeset) is { } product)
                    {
                        _items.Add((product, false));
                    }
                    break;
                case AddCategory(var slug):
                    if (await CreateAsync(Category(Prefixes[slug]), changeset) is { } added)
                    {
                        _categories.Add(added);
                    }
                    break;
            }
        }

        /// <summary>Notes who is where, and follows every URL so far.</summary>
        private async Task CheckAsync(string when, Dictionary<string, string>? previewed)
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var command = connection.Command(
                    """
                    SELECT CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END, r.entry_id
                    FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical'
                    """);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var entry = reader.GetGuid(1).ToString();
                    _lastAt[reader.GetString(0)] = entry;
                    live.Add(entry);
                }
            }
            foreach (var (url, entry) in _lastAt)
            {
                var expected = live.Contains(entry) ? entry : "404 gone";
                var found = await FollowAsync(url, null);
                Expect(found == expected, $"{when}, '{url}' leads to {found}; the page last there is {entry} ({(live.Contains(entry) ? "live" : "not live")}).");
                if (previewed?.TryGetValue(url, out var preview) == true)
                {
                    Expect(preview == expected, $"{when}, '{url}' leads to {expected}; its preview led to {preview}.");
                }
            }
        }

        private async Task<string> FollowAsync(string url, string? token)
        {
            for (var hop = 0; hop < 8; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"sites/main/resolve?path={Uri.EscapeDataString(url)}");
                if (token is not null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                using var response = await host.Query.SendAsync(request);
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return $"{(int)response.StatusCode} {(string?)json?["reason"]}";
                }
                if ((string?)json!["entry"]?["id"] is { } entry)
                {
                    return entry;
                }
                url = (string)json["location"]!;
            }
            return "a loop";
        }

        private static JsonObject Page(string slug, string? parent)
        {
            var body = new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" } };
            if (parent is not null)
            {
                body["parent"] = parent;
            }
            return body;
        }

        private static JsonObject Category(string slug) =>
            new() { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } };

        private static JsonObject Product(string slug, string category) =>
            new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };

        private async Task<string> PublishedAsync(JsonObject body)
        {
            var id = await CreateAsync(body, null);
            var published = await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject());
            Expect(published.Status == HttpStatusCode.OK, $"Publishing {body.ToJsonString()} answered {published.Json}");
            return id!;
        }

        private async Task<string?> CreateAsync(JsonObject body, string? changeset)
        {
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
            Expect(status == HttpStatusCode.Created, $"Creating {body.ToJsonString()} answered {(int)status}: {json}");
            return (string)json!["entry"]!["id"]!;
        }

        private async Task SetAsync(string entry, string changeset, string field, string value, string? locale = null)
        {
            var body = new JsonObject { ["set"] = new JsonObject { [field] = value }, ["changeset"] = changeset };
            if (locale is not null)
            {
                body["locale"] = locale;
            }
            var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
            // The step's changeset may already take the page down, and then it can't draft it too.
            Expect(status == HttpStatusCode.OK || (status == HttpStatusCode.BadRequest && ((string?)json?["detail"])?.Contains("unpublishes the entry", StringComparison.Ordinal) == true),
                $"Setting {field} of {entry} to '{value}' answered {(int)status}: {json}");
        }

        private async Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(HttpMethod method, string url, JsonObject body)
        {
            using var request = new HttpRequestMessage(method, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            using var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
        }

        private static void Expect(bool condition, string message)
        {
            if (!condition)
            {
                throw new PropertyFailure(message);
            }
        }
    }
}
