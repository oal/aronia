using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Schema;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>A change to where products, legal pages and stories are (the items), made in a changeset with the step's other changes.</summary>
public abstract record UrlCommand;

/// <summary>Moves a category's reference prefixes: everything below the category. It trades paths with the category or mount that is there.</summary>
public sealed record RenameCategory(int Category, int Slug) : UrlCommand;

/// <summary>Renames the stories' mount page, which is beside the category prefixes: it trades paths with them too.</summary>
public sealed record RenameMountPage(int Slug) : UrlCommand;

/// <summary>
/// Moves a category's prefixes or the mount page (0) to a path whatever is there: a category and the mount can share one as long as no
/// two pages below them get one URL (#311).
/// </summary>
public sealed record Join(int Prefix, int Slug) : UrlCommand;

/// <summary>Changes an item's path below its prefix.</summary>
public sealed record RenameItem(int Item, int Slug) : UrlCommand;

/// <summary>Moves an item below another prefix (nothing for a story).</summary>
public sealed record Recategorize(int Item, int Category) : UrlCommand;

/// <summary>Takes an item down.</summary>
public sealed record TakeDown(int Item) : UrlCommand;

/// <summary>Publishes one again.</summary>
public sealed record PutBack(int Item) : UrlCommand;

/// <summary>Publishes a new product or legal page.</summary>
public sealed record AddItem(bool Legal, int Category, int Slug) : UrlCommand;

/// <summary>Publishes a new category, whose prefix may be one another category left.</summary>
public sealed record AddCategory(int Slug) : UrlCommand;

/// <summary>
/// Publishes a manual prefix redirect from the category-prefix pool, or removes the one there: as gone (410) or to an
/// external URL (301). A rename or move must never change what it answers.
/// </summary>
public sealed record ManualPrefix(int Slug, bool Gone) : UrlCommand;

/// <summary>
/// Every URL that was ever a page's leads to the page that had it last, wherever that is now, or says it is gone; and the
/// preview of a changeset leads there before it is published. The programs move category prefixes and a mount over a small
/// pool of paths, among renames and moves of the pages below them: leaving, taking, swapping and returning to a path all
/// happen (#201, #278). Two types are below each category, so a category is two prefixes at one path.
/// The mount comes to a category's path beside it too, where no two pages may get one URL: a step that would give them one is
/// refused, and no other for that (#311). An editor's manual prefix redirect (301 or gone, 410) answers everything below it
/// that no page holds, and a rename or move never changes what it answers.
/// <see cref="RouteProperties"/> checks that redirects lead somewhere, not where to.
/// </summary>
public sealed class UrlHistoryProperties
{
    private static readonly string[] Prefixes = ["x", "y", "z", "w", "v", "x_b", "xyb", "x--b"];
    private static readonly string[] Slugs = ["a", "b", "c", "d", "a_b", "axb", "a--b"];

    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(60, n / 2) : 60;

    private static readonly Gen<UrlCommand> Command = Gen.Frequency(
        (8, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 7], (c, s) => (UrlCommand)new RenameCategory(c, s))),
        (3, Gen.Int[0, 7].Select(s => (UrlCommand)new RenameMountPage(s))),
        (3, Gen.Select(Gen.Int[0, 3], Gen.Int[0, 7], (p, s) => (UrlCommand)new Join(p, s))),
        (3, Gen.Select(Gen.Int[0, 9], Gen.Int[0, 6], (i, s) => (UrlCommand)new RenameItem(i, s))),
        (2, Gen.Select(Gen.Int[0, 9], Gen.Int[0, 5], (i, c) => (UrlCommand)new Recategorize(i, c))),
        (1, Gen.Int[0, 9].Select(i => (UrlCommand)new TakeDown(i))),
        (1, Gen.Int[0, 9].Select(i => (UrlCommand)new PutBack(i))),
        (2, Gen.Select(Gen.Bool, Gen.Int[0, 5], Gen.Int[0, 6], (l, c, s) => (UrlCommand)new AddItem(l, c, s))),
        (1, Gen.Int[0, 7].Select(s => (UrlCommand)new AddCategory(s))),
        (3, Gen.Select(Gen.Int[0, 7], Gen.Bool, (s, g) => (UrlCommand)new ManualPrefix(s, g))));

    private static readonly Gen<UrlCommand[][]> Program =
        Gen.Frequency((3, Command.Array[1, 1]), (2, Command.Array[2, 4])).Array[2, 14];

    /// <summary>
    /// A category moves off its prefix, an editor publishes a manual prefix there (301 or 410), and a page below the
    /// category is renamed: the manual prefix must keep answering where the page's earlier URL was.
    /// </summary>
    private static readonly Gen<UrlCommand[][]> ManualProgram = Gen.Select(
        Gen.Int[0, 2], Gen.Int[3, 7], Gen.Bool, Gen.Int[0, 2], Gen.Int[0, 6],
        (category, targetSlug, gone, itemChoice, newSlug) =>
        {
            var (item, oldSlug) = category switch
            {
                0 => (itemChoice % 2, itemChoice % 2 == 0 ? 0 : 1),
                1 => (2 + itemChoice % 2, itemChoice % 2 == 0 ? 0 : 2),
                _ => (4, 2),
            };
            var slug = newSlug == oldSlug ? (newSlug + 1) % Slugs.Length : newSlug;
            return new UrlCommand[][]
            {
                [new RenameCategory(category, targetSlug)],
                [new ManualPrefix(category, gone)],
                [new RenameItem(item, slug)],
                [new ManualPrefix(category, gone)],
            };
        });

    [Fact]
    public async Task Every_url_leads_to_the_page_that_had_it_last()
    {
        await Lanes.RunAsync(Iterations, programs => Program.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TwoTypesBelowACategory>(cms => cms.AddSite<MainSite>());
                await new Runner(host).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((step, i) => $"{i}: {string.Join("; ", step.Select(c => c.ToString()))}"))));
    }

    /// <summary>A class of its own, so that it runs beside the property above.</summary>
    public sealed class ManualPrefixes
    {
        [Fact]
        public async Task A_manual_prefix_keeps_answering_through_a_rename()
        {
            await Lanes.RunAsync(Iterations, programs => ManualProgram.SampleAsync(
                async program =>
                {
                    await using var host = await AroniaTestHost.StartAsync<TwoTypesBelowACategory>(cms => cms.AddSite<MainSite>());
                    await new Runner(host).RunAsync(program);
                },
                seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
                iter: programs,
                threads: 1,
                print: program => string.Join("\n", program.Select((step, i) => $"{i}: {string.Join("; ", step.Select(c => c.ToString()))}"))));
        }
    }

    /// <summary>The test model with legal pages below a category too, at the products' prefix, and stories right below their mount, where a product's slug is below its category.</summary>
    private sealed class TwoTypesBelowACategory : IContentModel
    {
        public static ContentModel Model { get; } = Edited();

        private static ContentModel Edited()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            JsonObject Type(string key) => manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!.AsObject();
            var (product, legal) = (Type("product"), Type("legalPage"));
            legal["route"] = product["route"]!.DeepClone();
            legal["fields"]!.AsArray().Add(product["fields"]!.AsArray().Single(f => (string?)f!["key"] == "category")!.DeepClone());
            Type("story")["route"]!["tokens"] = new JsonArray("mount:settings:newsPage", "slug");
            legal.Remove("parentTypes");
            legal.Remove("leaf");
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
        }
    }

    /// <summary>A page below a prefix, where the step so far leaves it.</summary>
    private sealed record Item(string Id, string Type, string Prefix, string Slug, bool Live = true);

    private sealed class Runner(AroniaTestHost host)
    {
        private const string ManualHref = "https://example.com/manual";
        private readonly List<string> _categories = [];
        private readonly Dictionary<string, string> _lastAt = new(StringComparer.Ordinal);
        /// <summary>The live manual prefix redirects, by the path below root they cover (x, y, ...): their entry and whether gone.</summary>
        private readonly Dictionary<string, (string Id, bool Gone)> _manual = new(StringComparer.Ordinal);
        /// <summary>URLs an editor's manual prefix has answered, which a rename or move must leave answered the same way.</summary>
        private readonly HashSet<string> _editorAt = new(StringComparer.Ordinal);
        /// <summary>URLs a manual prefix has covered: removing it may leave no history redirect, since it held them.</summary>
        private readonly HashSet<string> _underManual = new(StringComparer.Ordinal);
        private bool _comparedGone;
        /// <summary>The slugs of the categories and the mount page.</summary>
        private Dictionary<string, string> _prefixes = new(StringComparer.Ordinal);
        private List<Item> _items = [];
        private string _mount = "";

        public async Task RunAsync(UrlCommand[][] program)
        {
            var home = await PublishedAsync(Page("home", null));
            var products = await PublishedAsync(Page("products", home));
            _mount = await PublishedAsync(Page("news", products));
            _prefixes[_mount] = "news";
            await PublishedAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = _mount } });
            foreach (var slug in Prefixes[..3])
            {
                _categories.Add(await PublishedAsync(Category(slug)));
                _prefixes[_categories[^1]] = slug;
            }
            foreach (var (type, category, slug) in new[] { ("product", 0, "a"), ("legalPage", 0, "b"), ("product", 1, "a"), ("legalPage", 1, "c"), ("product", 2, "c") })
            {
                _items.Add(new Item(await PublishedAsync(Below(type, slug, _categories[category])), type, _categories[category], slug));
            }
            _items.Add(new Item(await PublishedAsync(new JsonObject
            {
                ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "a", ["heading"] = "a", ["publishedOn"] = "2027-03-01" },
            }), "story", _mount, "a"));
            await CheckAsync("At the start", null);
            for (var step = 0; step < program.Length; step++)
            {
                await StepAsync(program[step], $"After step {step} ({string.Join("; ", program[step].Select(c => c.ToString()))})");
            }
        }

        private async Task StepAsync(UrlCommand[] commands, string when)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            foreach (var command in commands.OfType<ManualPrefix>())
            {
                await ManualAsync(command);
            }
            if (!commands.Any(c => c is not ManualPrefix))
            {
                await CheckAsync(when, null);
                return;
            }
            var changeset = (string)(await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Step" })).Json!["id"]!;
            var (categories, items, prefixes) = (_categories.Count, _items.ToList(), new Dictionary<string, string>(_prefixes, StringComparer.Ordinal));
            foreach (var command in commands.Where(c => c is not ManualPrefix))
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
            var shared = SharedUrl();
            Expect(shared is null || published.Status != HttpStatusCode.OK, $"{when}: two pages would have {shared}, but publishing answered {(int)published.Status}: {published.Json}");
            if (published.Status != HttpStatusCode.OK)
            {
                // Two categories at one path may be refused for a prefix that is left of pages taken down.
                Expect(shared is not null || _categories.Select(c => _prefixes[c]).Distinct().Count() < _categories.Count || (string?)published.Json?["reason"] != "routeTaken", $"{when}: publishing was refused though no two pages would have one URL: {published.Json}");
                // Nothing to publish, or a story is put back without its date (its invariant part, which came down with it).
                Expect((int)published.Status is 409 or 422 or 400, $"{when}: publishing answered {(int)published.Status}: {published.Json}");
                await SendAsync(HttpMethod.Post, $"changesets/{changeset}/abandon", new JsonObject());
                _categories.RemoveRange(categories, _categories.Count - categories);
                (_items, _prefixes) = (items, prefixes);
                previewed.Clear();
            }
            await CheckAsync(when, previewed);
        }

        private async Task ExecuteAsync(UrlCommand command, string changeset)
        {
            switch (command)
            {
                case RenameCategory(var category, var slug):
                    await MovePrefixAsync(_categories[category % _categories.Count], Prefixes[slug], changeset);
                    break;
                case RenameMountPage(var slug):
                    await MovePrefixAsync(_mount, Prefixes[slug], changeset);
                    break;
                case Join(var prefix, var slug):
                    await SlugAsync(prefix == 0 ? _mount : _categories[(prefix - 1) % _categories.Count], Prefixes[slug], changeset);
                    break;
                case RenameItem(var item, var slug):
                    await PutAsync(item, i => i with { Slug = Slugs[slug] }, changeset);
                    break;
                case Recategorize(var item, var category) when _items[item % _items.Count].Type != "story":
                    await PutAsync(item, i => i with { Prefix = _categories[category % _categories.Count] }, changeset);
                    break;
                case TakeDown(var item):
                    var (index, down) = (item % _items.Count, _items[item % _items.Count]);
                    if ((await SendAsync(HttpMethod.Post, $"entries/{down.Id}/unpublish", new JsonObject { ["changeset"] = changeset })).Status == HttpStatusCode.OK)
                    {
                        _items[index] = down with { Live = false };
                    }
                    break;
                case PutBack(var item):
                    await PutAsync(item, i => i, changeset);
                    break;
                case AddItem(var legal, var category, var slug):
                    var added = new Item("", legal ? "legalPage" : "product", _categories[category % _categories.Count], Slugs[slug]);
                    if (!Taken(added))
                    {
                        _items.Add(added with { Id = await CreateAsync(Below(added.Type, added.Slug, added.Prefix), changeset) });
                    }
                    break;
                case AddCategory(var slug) when !_categories.Any(c => _prefixes[c] == Prefixes[slug]):
                    _categories.Add(await CreateAsync(Category(Prefixes[slug]), changeset));
                    _prefixes[_categories[^1]] = Prefixes[slug];
                    break;
            }
        }

        /// <summary>Publishes a manual prefix redirect from a path of the pool, or removes the one there.</summary>
        private async Task ManualAsync(ManualPrefix command)
        {
            var slug = Prefixes[command.Slug % Prefixes.Length];
            var path = $"/products/{slug}";
            if (_manual.Remove(path, out var live))
            {
                var unpublished = await SendAsync(HttpMethod.Post, $"entries/{live.Id}/unpublish", new JsonObject());
                Expect(unpublished.Status == HttpStatusCode.OK, $"Unpublishing the manual prefix '{path}/*' answered {unpublished.Json}");
                return;
            }
            var fields = new JsonObject { ["from"] = $"{path}/*" };
            if (command.Gone)
            {
                fields["status"] = 410;
            }
            else
            {
                fields["to"] = new JsonObject { ["kind"] = "external", ["href"] = ManualHref };
            }
            var id = await CreateAsync(new JsonObject { ["type"] = "redirect", ["site"] = "main", ["fields"] = fields }, null);
            var published = await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject());
            Expect(published.Status == HttpStatusCode.OK, $"Publishing the manual prefix '{path}/*' answered {published.Json}");
            _manual[path] = (id, command.Gone);
            await RememberManualAsync(path);
        }

        /// <summary>Notes the URLs below a new manual prefix that no page held when it was published: it answers them now.</summary>
        private async Task RememberManualAsync(string path)
        {
            var taken = new HashSet<string>(StringComparer.Ordinal);
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var command = connection.Command(
                    """
                    SELECT CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END
                    FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id
                    WHERE r.kind = 'canonical' OR (r.kind = 'redirect' AND r.source_entry_id IS NULL)
                    """);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    taken.Add(reader.GetString(0));
                }
            }
            foreach (var url in _lastAt.Keys)
            {
                if (url.StartsWith(path + "/", StringComparison.Ordinal) && !taken.Contains(url))
                {
                    _editorAt.Add(url);
                }
            }
        }

        /// <summary>Gives a category or the mount page a slug; what has it takes the other's, as two can't be at one path.</summary>
        private async Task MovePrefixAsync(string entry, string slug, string changeset)
        {
            var was = _prefixes[entry];
            if (_prefixes.FirstOrDefault(p => p.Value == slug).Key is { } holder && holder != entry)
            {
                await SlugAsync(holder, was, changeset);
            }
            await SlugAsync(entry, slug, changeset);
        }

        private async Task SlugAsync(string id, string value, string changeset)
        {
            Expect(await SetAsync(id, changeset, "slug", value, id == _mount ? null : "en"), $"'{id}' can't be renamed.");
            _prefixes[id] = value;
        }

        /// <summary>A URL the step would give to two pages, or a path to two categories with pages of one type, whose prefixes can't share it.</summary>
        private string? SharedUrl()
        {
            var live = _items.Where(i => i.Live).ToList();
            return live.Select(i => $"{_prefixes[i.Prefix]}/{i.Slug}")
                .Concat(live.Where(i => i.Prefix != _mount).Select(i => (i.Prefix, i.Type)).Distinct().Select(p => $"{_prefixes[p.Prefix]} ({p.Type})"))
                .GroupBy(url => url, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)?.Key;
        }

        /// <summary>Drafts an item where the change has it, which publishes it again too; nothing when another item is there.</summary>
        private async Task PutAsync(int item, Func<Item, Item> change, string changeset)
        {
            var index = item % _items.Count;
            var (was, now) = (_items[index], change(_items[index]) with { Live = true });
            if (Taken(now))
            {
                return;
            }
            // A draft of its own in any case, so that the changeset publishes it.
            var drafted = await SetAsync(was.Id, changeset, was.Type == "product" ? "name" : "heading", $"again {Guid.NewGuid():N}");
            if (drafted && now.Slug != was.Slug)
            {
                await SetAsync(was.Id, changeset, "slug", now.Slug);
            }
            if (drafted && now.Prefix != was.Prefix)
            {
                await SetAsync(was.Id, changeset, "category", now.Prefix);
            }
            if (drafted)
            {
                _items[index] = now;
            }
        }

        private bool Taken(Item item) => _items.Any(i => i.Live && i.Id != item.Id && i.Prefix == item.Prefix && i.Slug == item.Slug);

        /// <summary>Notes who is where, and follows every URL so far.</summary>
        private async Task CheckAsync(string when, Dictionary<string, string>? previewed)
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            var currently = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    var url = reader.GetString(0);
                    _lastAt[url] = entry;
                    currently[url] = entry;
                    live.Add(entry);
                }
            }
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var command = connection.Command(Invariants.SharedUrlsSql);
                Expect(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0, $"{when}, two pages have one URL.");
            }
            foreach (var url in _lastAt.Keys)
            {
                if (ManualAt(url, out _))
                {
                    _underManual.Add(url);
                }
            }
            _editorAt.RemoveWhere(url => currently.ContainsKey(url) || !ManualAt(url, out _));
            string? Expected(string url, string entry)
            {
                if (currently.TryGetValue(url, out var here))
                {
                    return here;
                }
                if (_editorAt.Contains(url) && ManualAt(url, out var manual))
                {
                    return manual;
                }
                if (_underManual.Contains(url))
                {
                    // A manual prefix covered the URL: its history redirect may be absent or held back while it lived.
                    return null;
                }
                return live.Contains(entry) ? entry : "404 gone";
            }
            foreach (var (url, entry) in _lastAt)
            {
                var expected = Expected(url, entry);
                if (expected is null)
                {
                    continue;
                }
                var found = await FollowAsync(url, null);
                Expect(found == expected, $"{when}, '{url}' leads to {found}; expected {expected} (the page last there is {entry}).");
                if (previewed?.TryGetValue(url, out var preview) == true)
                {
                    Expect(preview == expected, $"{when}, '{url}' leads to {expected}; its preview led to {preview}.");
                }
                // The same address in another letter case reaches the same place, in one redirect to the canonical address
                // when a page lives there, and never loops.
                var upper = url.ToUpperInvariant();
                if (upper != url && !_editorAt.Contains(url))
                {
                    var foundUpper = await FollowAsync(upper, null);
                    Expect(foundUpper == expected, $"{when}, '{upper}' leads to {foundUpper}; expected {expected}, as '{url}' does.");
                    if (currently.ContainsKey(url))
                    {
                        var hop = await FirstHopAsync(upper);
                        Expect(hop == $"301 {url}", $"{when}, '{upper}' makes its first hop to {hop}, expected the canonical '301 {url}'.");
                    }
                }
            }
            // A manual prefix answers everything below it that no page holds now, whatever renames and moves happened.
            foreach (var path in _manual.Keys)
            {
                var url = $"{path}/never";
                Expect(ManualAt(url, out var expected), $"{when}, the model's manual prefix doesn't match '{url}'.");
                var found = await FollowAsync(url, null);
                Expect(found == expected, $"{when}, the manual prefix '{path}/*' answers '{found}' at '{url}', expected {expected}.");
            }
            if (!_comparedGone && _manual.Values.Any(m => m.Gone))
            {
                _comparedGone = true;
                var (_, _, differences) = await LeadsSomewhere.CompareAsync(host, "main", _lastAt.Keys.ToArray());
                Expect(differences.Count == 0, $"{when}, LeadsSomewhere differs from resolve: {string.Join("; ", differences)}");
            }
        }

        /// <summary>What a manual prefix answers for a path below it, when one covers it (the deeper prefix wins).</summary>
        private bool ManualAt(string url, out string answer)
        {
            string? best = null;
            var gone = false;
            foreach (var (path, manual) in _manual)
            {
                if (url.StartsWith($"{path}/", StringComparison.Ordinal) && (best is null || path.Length > best.Length))
                {
                    best = path;
                    gone = manual.Gone;
                }
            }
            answer = best is null ? "" : gone ? "410 gone" : $"301 {ManualHref}{url[best.Length..]}";
            return best is not null;
        }

        /// <summary>What resolve answers for one path in one request: the redirect's status and location, an entry, a gone answer or the problem.</summary>
        private async Task<string> FirstHopAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"sites/main/resolve?path={Uri.EscapeDataString(path)}");
            using var response = await host.Query.SendAsync(request);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return $"{(int)response.StatusCode} {(string?)json?["reason"]}";
            }
            if ((string?)json!["kind"] == "redirect")
            {
                return $"{(int?)json["status"]} {(string?)json["location"]}";
            }
            return (string?)json["kind"] == "gone" ? "410 gone" : "entry";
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
                if ((string?)json!["kind"] == "gone")
                {
                    return "410 gone";
                }
                if ((string?)json!["entry"]?["id"] is { } entry)
                {
                    return entry;
                }
                if ((string?)json!["location"] is not { } location)
                {
                    return $"unexpected {json.ToJsonString()}";
                }
                if (!location.StartsWith('/'))
                {
                    return $"{(int?)json["status"] ?? 0} {location}";
                }
                url = location;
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

        private static JsonObject Below(string type, string slug, string category) =>
            new() { ["type"] = type, ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, [type == "product" ? "name" : "heading"] = slug, ["category"] = category } };

        private async Task<string> PublishedAsync(JsonObject body)
        {
            var id = await CreateAsync(body, null);
            var published = await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject());
            Expect(published.Status == HttpStatusCode.OK, $"Publishing {body.ToJsonString()} answered {published.Json}");
            return id;
        }

        private async Task<string> CreateAsync(JsonObject body, string? changeset)
        {
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
            Expect(status == HttpStatusCode.Created, $"Creating {body.ToJsonString()} answered {(int)status}: {json}");
            return (string)json!["entry"]!["id"]!;
        }

        /// <summary>Drafts a value in the step's changeset; false where that takes the page down, so that it can't draft it too.</summary>
        private async Task<bool> SetAsync(string entry, string changeset, string field, string value, string? locale = null)
        {
            var body = new JsonObject { ["set"] = new JsonObject { [field] = value }, ["changeset"] = changeset };
            if (locale is not null)
            {
                body["locale"] = locale;
            }
            var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
            var takesDown = status == HttpStatusCode.BadRequest && ((string?)json?["detail"])?.Contains("unpublishes the entry", StringComparison.Ordinal) == true;
            Expect(status == HttpStatusCode.OK || takesDown, $"Setting {field} of {entry} to '{value}' answered {(int)status}: {json}");
            return !takesDown;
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
