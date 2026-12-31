using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// The Query API's consistency properties (docs/spec/11-dx-testing.md#consistency-tests-the-project-itself-keeps):
/// the Authoring API's view of a published entry and its published document agree field by field over random content
/// of every field kind and two locales; and reading a preview stack returns the same data as publishing its layers in
/// order and reading the result (listings, sorting, filters, routes and resolve included).
/// </summary>
public sealed class QueryProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(5, n / 2) : 15;

    private static string? Seed => Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    // ---------------------------------------------------------------------------------------------------------------
    // Read models agree
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly Gen<string> Word = Gen.String[Gen.Char["abcdefghijklmnopqrstuvwxyzæøå"], 1, 8];

    private static readonly Gen<string> SlugWord = Gen.String[Gen.Char["abcdefghijklmnopqrstuvwxyz"], 1, 8];

    private static readonly Gen<string> Text = Gen.Select(Word.Array[1, 5], words => string.Join(' ', words));

    private static Gen<JsonNode?> Nullable(Gen<JsonNode?> gen) => Gen.Frequency((1, Gen.Const((JsonNode?)null)), (3, gen));

    private static Gen<JsonNode?> Node<T>(Gen<T> gen) => Gen.Select(gen, v => (JsonNode?)JsonValue.Create(v));

    private static readonly Gen<JsonNode?> RichText = Gen.Select(Text.Array[0, 3], paragraphs => (JsonNode?)new JsonObject
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray([.. paragraphs.Select(p => (JsonNode)new JsonObject
        {
            ["type"] = "paragraph",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = p }),
        })]),
    });

    private static readonly Gen<JsonNode?> Date = Gen.Select(Gen.Int[0, 3000], d => (JsonNode?)JsonValue.Create(new DateOnly(2025, 1, 1).AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    /// <summary>A landing page's fields: a value of every kind it has (within its constraints), nulls where allowed.</summary>
    private static readonly Gen<JsonObject> LandingFields = Gen.Select(
        Gen.Select(SlugWord, Text, Nullable(Node(Text)), RichText, Gen.Int[0, 600], Gen.Long[0, 1_000_000], Nullable(Node(Gen.Int[0, 40].Select(r => r / 4.0)))),
        Gen.Select(Gen.Bool, Date, Nullable(Node(Gen.Int[0, 1439].Select(m => $"{m / 60:D2}:{m % 60:D2}:00"))),
            Nullable(Node(Gen.Int[0, 100_000].Select(m => new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(m * 7).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)))),
            Gen.Int[0, 100_000].Select(c => (c / 100m).ToString(CultureInfo.InvariantCulture)), Gen.OneOfConst("draft", "inReview", "published")),
        Gen.Select(Word.Array[0, 5], Gen.Int[0, 10].Array[0, 4], Gen.OneOfConst("draft", "inReview", "published").Array[0, 3], Nullable(Node(SlugWord.Select(w => "s-" + w))),
            Nullable(Gen.Select(Gen.Int[-90, 90], Gen.Int[-180, 180], (lat, lon) => (JsonNode?)new JsonObject { ["lat"] = lat, ["lng"] = lon })),
            Gen.Select(Word, Nullable(Node(Text)), (label, text) => (label, text)).Array[0, 3]),
        (a, b, c) =>
        {
            var (slug, heading, summary, body, minutes, views, rating) = a;
            var (featured, published, opens, start, price, status) = b;
            var (keywords, scores, history, alias, location, links) = c;
            return new JsonObject
            {
                ["slug"] = "p-" + slug, ["heading"] = heading.Length > 80 ? heading[..80] : heading, ["summary"] = summary, ["tagline"] = heading, ["body"] = body,
                ["readingMinutes"] = minutes, ["views"] = views, ["rating"] = rating, ["featured"] = featured, ["publishedOn"] = published, ["opensAt"] = opens,
                ["eventStart"] = start, ["price"] = price, ["status"] = status,
                ["keywords"] = new JsonArray([.. keywords.Select(k => (JsonNode)k)]), ["scores"] = new JsonArray([.. scores.Select(s => (JsonNode)s)]),
                ["history"] = new JsonArray([.. history.Select(h => (JsonNode)h)]), ["alias"] = alias, ["location"] = location,
                ["promos"] = new JsonArray([.. links.Take(2).Select(l => (JsonNode)new JsonObject { ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = l.text?.DeepClone() } })]),
                ["teaser"] = body?.DeepClone(),
                ["links"] = new JsonArray([.. links.Select(l => (JsonNode)new JsonObject { ["fields"] = new JsonObject { ["label"] = l.label } })]),
            };
        });

    /// <summary>An article's fields in a locale (localized ones) and its invariant ones.</summary>
    private static readonly Gen<(JsonObject En, JsonObject? Nb, bool Tagged)> ArticleFields = Gen.Select(SlugWord, Text, Nullable(Node(Text)), RichText, Date, Gen.Bool,
        Gen.Select(SlugWord, Text, Nullable(Node(Text)), RichText, Gen.Bool, (slug, heading, summary, body, has) => has ? (slug, heading, summary, body) : default((string, string, JsonNode?, JsonNode?)?)),
        (slug, heading, summary, body, published, tagged, nb) => (
            new JsonObject { ["slug"] = "a-" + slug, ["heading"] = heading, ["summary"] = summary, ["body"] = body, ["publishedOn"] = published,
                ["seo"] = new JsonObject { ["title"] = heading, ["noIndex"] = tagged }, ["memberNote"] = summary?.DeepClone(), ["editorNote"] = tagged ? heading : null },
            nb is { } n ? new JsonObject { ["slug"] = "b-" + n.Item1, ["heading"] = n.Item2, ["summary"] = n.Item3, ["body"] = n.Item4, ["memberNote"] = n.Item2 } : null,
            tagged));

    [Fact]
    public async Task The_authoring_view_of_a_published_entry_and_its_published_document_agree()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var api = new Api(host);
        var author = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["bio"] = "Writes" } });
        var tag = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "News" } });
        var root = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01" } });
        var docsRoot = await api.CreateAndPublishAsync(new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01", ["author"] = author },
        });
        await api.AddAndPublishLocaleAsync(docsRoot, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        var members = (string)(await api.SendAsync(HttpMethod.Post, "tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        }, HttpStatusCode.Created))["secret"]!;
        var n = 0;

        await Gen.Select(LandingFields, ArticleFields).SampleAsync(async sample =>
        {
            var (landing, article) = sample;
            var i = Interlocked.Increment(ref n);
            landing["slug"] = $"{landing["slug"]}-{i}";
            var page = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["parent"] = root, ["fields"] = landing });
            await CompareAsync(api, page, "main", "en");

            var (en, nb, tagged) = article;
            en["slug"] = $"{en["slug"]}-{i}";
            en["author"] = author;
            en["tags"] = tagged ? new JsonArray(tag) : new JsonArray();
            var id = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "article", ["site"] = "docs", ["parent"] = docsRoot, ["fields"] = en });
            if (nb is not null)
            {
                nb["slug"] = $"{nb["slug"]}-{i}";
                await api.AddAndPublishLocaleAsync(id, "nb", nb);
                await CompareAsync(api, id, "docs", "nb", members);
            }
            await CompareAsync(api, id, "docs", "en", members);
        }, seed: Seed, iter: Iterations, threads: 1, print: s => s.Item1.ToJsonString() + "\n" + s.Item2.En.ToJsonString() + "\n" + s.Item2.Nb?.ToJsonString());
    }

    /// <summary>The test model's fields and computed values with a visibility (M20-B): who of an anonymous reader and a member reads each.</summary>
    private static readonly Dictionary<string, (bool Anonymous, bool Member)> Hidden = new(StringComparer.Ordinal)
    {
        ["memberNote"] = (false, true), ["memberPick"] = (false, true), ["editorNote"] = (false, false), ["memberFile"] = (false, true),
        ["memberNoteLine"] = (false, true), ["editorNoteLine"] = (false, false),
    };

    /// <summary>
    /// Every field of the authoring view equals the Query API's (references compared by id, the stub's title and URL
    /// aside); a field with a visibility is in the published document only for a reader it admits (M20-B).
    /// </summary>
    private static async Task CompareAsync(Api api, string id, string site, string locale, string? member = null)
    {
        var authoring = (await api.AuthoringAsync($"entries/{id}?locale={locale}"))["fields"]!.AsObject();
        var query = await api.QueryAsync($"entries/{id}?site={site}&locale={locale}");
        Assert.Equal(locale, (string?)query["locale"]);
        var fields = query["fields"]!.AsObject();
        var asMember = member is null ? null : (await api.QueryAsync($"entries/{id}?site={site}&locale={locale}", member))["fields"]!.AsObject();
        foreach (var (key, value) in authoring)
        {
            if (Hidden.TryGetValue(key, out var reads))
            {
                Assert.True(fields.ContainsKey(key) == reads.Anonymous, $"{id} ({locale}): '{key}' for an anonymous reader");
                if (asMember is not null)
                {
                    Assert.True(asMember.ContainsKey(key) == reads.Member, $"{id} ({locale}): '{key}' for a member");
                    Assert.True(!reads.Member || Agree(Normalize(value), Normalize(asMember[key])), $"{id} ({locale}) '{key}': authoring {value?.ToJsonString()} | member {asMember[key]?.ToJsonString()}");
                }
                continue;
            }
            Assert.True(fields.ContainsKey(key), $"{id} ({locale}): the published document has no '{key}'");
            var expected = Normalize(value);
            var actual = Normalize(fields[key]);
            Assert.True(Agree(expected, actual), $"{id} ({locale}) '{key}': authoring {expected?.ToJsonString()} | query {actual?.ToJsonString()}");
        }
        Assert.Equal((string?)query["sys"]!["title"], (string?)(await api.AuthoringAsync($"entries/{id}?locale={locale}"))["sys"]!["title"]);
    }

    /// <summary>
    /// Equal values, where the Query API's objects may also carry a renamed field's earlier key beside it with the same
    /// value (a deprecated alias, docs/spec/06-api.md), which the authoring view doesn't serve.
    /// </summary>
    private static bool Agree(JsonNode? expected, JsonNode? actual)
    {
        if (expected is JsonObject e && actual is JsonObject a)
        {
            return e.All(p => a.ContainsKey(p.Key) && Agree(p.Value, a[p.Key]))
                && a.Where(p => !e.ContainsKey(p.Key)).All(extra => e.Any(p => JsonNode.DeepEquals(p.Value, extra.Value)));
        }
        if (expected is JsonArray ea && actual is JsonArray aa)
        {
            return ea.Count == aa.Count && ea.Zip(aa).All(pair => Agree(pair.First, pair.Second));
        }
        return JsonNode.DeepEquals(expected, actual);
    }

    /// <summary>References become their ids (a stub's title and URL are read-time additions); everything else as is.</summary>
    private static JsonNode? Normalize(JsonNode? node) => node switch
    {
        JsonObject obj when obj.ContainsKey("id") && obj.Count <= 4 && (obj.ContainsKey("sys") || obj.Count == 1 || obj.ContainsKey("type") && !obj.ContainsKey("fields")) => JsonValue.Create((string?)obj["id"]),
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Normalize(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Normalize)]),
        _ => node?.DeepClone(),
    };

    // ---------------------------------------------------------------------------------------------------------------
    // Preview equivalence
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A change in a layer: the shared drafts (layer 0) or one of two changesets (layers 1 and 2, published in that order).</summary>
    public abstract record LayerChange(int Layer);

    /// <summary>Sets a page's reading minutes, summary or slug (a variant of its own, so slugs never collide).</summary>
    public sealed record SetField(int Layer, int Page, string Field, int Value) : LayerChange(Layer);

    /// <summary>
    /// A page that exists only in the layer, under the root (-1) or under page 0; created in a changeset under the root
    /// with <paramref name="After"/> 0, right after page 0 (which is never taken down) instead of after its siblings; with 1,
    /// right after the last of pages 0 to 2 the changeset still has at the top level (not one deleted first, nor one this
    /// changeset has moved under another page, which isn't a sibling in its view any more, #329; one only the other changeset
    /// moves still is), which records the key a page appended there gets when it publishes: sort-key ties on purpose,
    /// which publishing moves on (finding 21).
    /// </summary>
    public sealed record NewPage(int Layer, int Minutes, int Parent = -1, int After = -1) : LayerChange(Layer);

    /// <summary>
    /// A page the layer creates under a new page it sees (its own or a shared draft's; <paramref name="Under"/> picks one), so
    /// pages go levels deep below one that only another layer has (#283). Left out while there is none.
    /// </summary>
    public sealed record NewBelow(int Layer, int Under) : LayerChange(Layer);

    /// <summary>
    /// Moves a page in a changeset, with what is below it: under a page with a lower number, or (<paramref name="Target"/> from
    /// <see cref="Pages"/> on) under a new page of the shared drafts, which the changeset doesn't have (#283).
    /// </summary>
    public sealed record MovePage(int Layer, int Page, int Target) : LayerChange(Layer);

    /// <summary>
    /// Points the settings in a layer at another page to mount the stories under (page 0 before): one that is never taken down, or
    /// (<paramref name="Target"/> from <see cref="Pages"/> on) a new page the layer sees. Another layer may rename or move either (#301).
    /// </summary>
    public sealed record PointMount(int Layer, int Target) : LayerChange(Layer);

    /// <summary>A story only the layer has; its address starts with the mount's.</summary>
    public sealed record NewStory(int Layer) : LayerChange(Layer);

    /// <summary>Takes a page down in a changeset (a tombstone).</summary>
    public sealed record Unpublish(int Layer, int Page) : LayerChange(Layer);

    /// <summary>Deletes a page in a changeset.</summary>
    public sealed record Delete(int Layer, int Page) : LayerChange(Layer);

    /// <summary>Drafts a part of the localized article in the docs site: its invariant <c>publishedOn</c>, or the en or nb heading.</summary>
    public sealed record SetArticle(int Layer, string Part, int Value) : LayerChange(Layer);

    /// <summary>Unpublishes the localized article in a changeset: the whole entry (null) or its nb variant.</summary>
    public sealed record UnpublishArticle(int Layer, string? Locale) : LayerChange(Layer);

    /// <summary>
    /// Drafts a part of an author that was never published (created in the shared drafts, with an en variant): its invariant
    /// <c>handle</c>, or the en or nb bio (nb is added by the layer). A changeset's layer alone has no document of it, or
    /// one without the rest of the entry (#270).
    /// </summary>
    public sealed record SetAuthor(int Layer, string Part, int Value) : LayerChange(Layer);

    /// <summary>
    /// Restores in a changeset a page deleted before the layers were written (with a shared draft of its summary left over,
    /// when <paramref name="Leftover"/>): the changeset may then draft it, its first draft copying that leftover draft.
    /// </summary>
    public sealed record RestorePage(int Layer, int Page, bool Leftover) : LayerChange(Layer);

    private const int Pages = 5;

    /// <summary>Pages 3 and 4 are children of page 0, so a slug change of page 0 in one layer moves pages another layer drafts.</summary>
    private static int? ParentPage(int page) => page >= 3 ? 0 : null;

    /// <summary>
    /// The changes; on a site with fallback routing (the hosts site) without unpublishing the article's nb variant, nor
    /// bringing en back alone after a whole-entry unpublish (<see cref="PreviewProgram"/>): a stack serves the published
    /// fallback routes only (it doesn't plan its own), so the nb path would be gone in the stack and served from en's
    /// content once published.
    /// </summary>
    private static Gen<LayerChange> ChangeFor(bool fallbackRouting) => Gen.Frequency(
        (6, Gen.Select(Gen.Int[0, 2], Gen.Int[0, Pages - 1], Gen.OneOfConst("readingMinutes", "summary", "slug"), Gen.Int[0, 60], (l, p, f, v) => (LayerChange)new SetField(l, p, f, v))),
        (3, Gen.Select(Gen.Int[0, 2], Gen.Int[0, 60], Gen.Int[-1, 0], Gen.Int[-1, 1], (l, m, parent, after) => (LayerChange)new NewPage(l, m, parent, after))),
        (3, Gen.Select(Gen.Int[0, 2], Gen.Int[0, 5], (l, under) => (LayerChange)new NewBelow(l, under))),
        (3, Gen.Select(Gen.Int[1, 2], Gen.Int[1, Pages - 1], Gen.Int[0, Pages + 5], (l, p, target) => (LayerChange)new MovePage(l, p, target))),
        (2, Gen.Select(Gen.Int[0, 2], Gen.Int[0, Pages + 5], (l, target) => (LayerChange)new PointMount(l, target))),
        (2, Gen.Select(Gen.Int[0, 2], l => (LayerChange)new NewStory(l))),
        (1, Gen.Select(Gen.Int[1, 2], Gen.Int[1, Pages - 1], (l, p) => (LayerChange)new Unpublish(l, p))),
        (1, Gen.Select(Gen.Int[1, 2], Gen.Int[1, Pages - 1], (l, p) => (LayerChange)new Delete(l, p))),
        (2, Gen.Select(Gen.Int[0, 2], Gen.OneOfConst("invariant", "en", "nb"), Gen.Int[0, 60], (l, part, v) => (LayerChange)new SetArticle(l, part, v))),
        (2, Gen.Select(Gen.Int[0, 2], Gen.OneOfConst("invariant", "en", "nb"), Gen.Int[0, 60], (l, part, v) => (LayerChange)new SetAuthor(l, part, v))),
        (1, Gen.Select(Gen.Int[1, 2], fallbackRouting ? Gen.Const((string?)null) : Gen.OneOfConst<string?>(null, "nb"), (l, locale) => (LayerChange)new UnpublishArticle(l, locale))),
        (1, Gen.Select(Gen.Int[1, 2], Gen.Int[1, Pages - 1], Gen.Bool, (l, p, leftover) => (LayerChange)new RestorePage(l, p, leftover))));

    /// <summary>
    /// Changes to the shared drafts and two changesets. An entry may be drafted in several layers (the stack merges them
    /// field by field, as publishing the layers in order does), but a field only in one: the same field changed in two
    /// would be a conflict that blocks a publish. A page is taken down (unpublished or deleted) at most once, never in a
    /// layer that also drafts it, and a deleted page isn't drafted in a later changeset (that publish would be refused);
    /// an unpublished one may be (its draft puts it back). Page 0 (a parent) is never taken down. The localized article
    /// follows the same rules per part; after a whole-entry unpublish, a higher changeset that drafts a variant also drafts
    /// the invariant part (publishing a variant whose invariant part isn't published is refused, which would stop the
    /// changeset's other changes too). A page a changeset restores was deleted before the layers: nothing else takes it
    /// down, and only the restoring changeset drafts it, after the restore. A page moves only under one before it, or a new one,
    /// so the changesets' moves never make a cycle together.
    /// </summary>
    private static Gen<(int[] Minutes, LayerChange[] Changes)> PreviewProgram(bool fallbackRouting) => Gen.Select(Gen.Int[0, 60].Array[Pages], ChangeFor(fallbackRouting).Array[1, 14], (minutes, changes) =>
    {
        var fieldOwner = new Dictionary<(int Page, string Field), int>();
        var takenDown = new Dictionary<int, LayerChange>();
        var drafted = new HashSet<(int Page, int Layer)>();
        var deletedFirst = changes.OfType<RestorePage>().DistinctBy(r => r.Page).ToDictionary(r => r.Page);
        var restored = new HashSet<int>();
        var kept = changes.Where(c => c switch
        {
            RestorePage r => deletedFirst[r.Page] == r && restored.Add(r.Page),
            SetField s when deletedFirst.TryGetValue(s.Page, out var r) => r.Layer == s.Layer && restored.Contains(s.Page)
                && (fieldOwner.TryAdd((s.Page, s.Field), s.Layer) || fieldOwner[(s.Page, s.Field)] == s.Layer) && (drafted.Add((s.Page, s.Layer)) || true),
            Unpublish u when deletedFirst.ContainsKey(u.Page) => false,
            Delete d when deletedFirst.ContainsKey(d.Page) => false,
            SetField s when takenDown.TryGetValue(s.Page, out var down) && (down.Layer == s.Layer || (down is Delete && down.Layer < s.Layer)) => false,
            SetField s => (fieldOwner.TryAdd((s.Page, s.Field), s.Layer) || fieldOwner[(s.Page, s.Field)] == s.Layer) && (drafted.Add((s.Page, s.Layer)) || true),
            Unpublish u when takenDown.ContainsKey(u.Page) => false,
            Delete d when takenDown.ContainsKey(d.Page) => false,
            Unpublish u => !drafted.Contains((u.Page, u.Layer)) && takenDown.TryAdd(u.Page, u),
            Delete d => !drafted.Any(x => x.Page == d.Page && x.Layer >= d.Layer) && takenDown.TryAdd(d.Page, d),
            SetArticle a when takenDown.TryGetValue(-1, out var down) && down.Layer == a.Layer => false,
            SetArticle a => (fieldOwner.TryAdd((-1, a.Part), a.Layer) || fieldOwner[(-1, a.Part)] == a.Layer) && (drafted.Add((-1, a.Layer)) || true),
            SetAuthor a => fieldOwner.TryAdd((-2, a.Part), a.Layer) || fieldOwner[(-2, a.Part)] == a.Layer,
            PointMount m => fieldOwner.TryAdd((-3, "newsPage"), m.Layer) || fieldOwner[(-3, "newsPage")] == m.Layer,
            UnpublishArticle u => !drafted.Contains((-1, u.Layer)) && takenDown.TryAdd(-1, u),
            _ => true,
        }).ToList();
        // A page taken down or restored doesn't move, and has no pages moved under it nor stories mounted there (a page with pages below it isn't taken down).
        bool Stays(int page) => !takenDown.ContainsKey(page) && !deletedFirst.ContainsKey(page);
        kept.RemoveAll(c => c is MovePage m && (!Stays(m.Page) || (m.Target < Pages && (m.Target >= m.Page || !Stays(m.Target)))));
        kept.RemoveAll(c => c is PointMount { Target: < Pages } m && !Stays(m.Target));
        if (takenDown.GetValueOrDefault(-1) is UnpublishArticle { Locale: null } whole)
        {
            kept.RemoveAll(c => c is SetArticle { Part: not "invariant" } variant && variant.Layer > whole.Layer
                && !kept.Any(i => i is SetArticle { Part: "invariant" } inv && inv.Layer > whole.Layer && inv.Layer <= variant.Layer));
            // With fallback routing, en coming back alone gives nb a fallback route when published, which a stack doesn't
            // plan (above): en comes back only with nb.
            var nbBack = kept.Any(c => c is SetArticle { Part: "nb" } nb && nb.Layer > whole.Layer);
            if (fallbackRouting && !nbBack)
            {
                kept.RemoveAll(c => c is SetArticle { Part: "en" } en && en.Layer > whole.Layer);
            }
        }
        return (minutes, kept.ToArray());
    });

    /// <summary>
    /// The main site's pages, and a localized article in <paramref name="localized"/>: the docs site (a locale prefix), or
    /// the hosts site (a host per locale: the article's paths are the same in both locales and resolve with the locale,
    /// and it references an en-only page that nb serves from its fallback's content, below which a page's breadcrumbs
    /// in nb are nb's).
    /// </summary>
    [Theory]
    [InlineData("docs")]
    [InlineData("hosts")]
    public async Task Reading_a_stack_returns_what_publishing_its_layers_in_order_returns(string localized)
    {
        var hosts = localized == "hosts";
        await Lanes.RunAsync(Iterations, programs => PreviewProgram(hosts).SampleAsync(async program =>
        {
            await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            {
                cms.AddSite<MainSite>().AddSite<DocsSite>();
                if (hosts)
                {
                    cms.AddSite<HostsSite>();
                }
            });
            var api = new Api(host);
            var root = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01" } });
            var pages = new List<string>();
            for (var p = 0; p < Pages; p++)
            {
                pages.Add(await api.CreateAndPublishAsync(new JsonObject
                {
                    ["type"] = "landingPage", ["site"] = "main", ["parent"] = ParentPage(p) is { } parentPage ? pages[parentPage] : root,
                    ["fields"] = new JsonObject { ["slug"] = $"page-{p}", ["heading"] = $"Page {p}", ["publishedOn"] = "2027-01-01", ["readingMinutes"] = program.Minutes[p] },
                }));
            }
            var settings = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = pages[0] } });
            await api.CreateAndPublishAsync(Story("told"));
            var docsAuthor = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari" } });
            var docsRoot = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "article", ["site"] = localized, ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01", ["author"] = docsAuthor } });
            await api.AddAndPublishLocaleAsync(docsRoot, "nb", new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" });
            var articleFields = new JsonObject { ["slug"] = "x", ["heading"] = "X", ["publishedOn"] = "2027-01-01", ["author"] = docsAuthor };
            if (hosts)
            {
                // Live in en only: nb serves it at its fallback route, and the article's reference to it is that URL in nb.
                var only = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "article", ["site"] = localized, ["parent"] = docsRoot, ["fields"] = new JsonObject { ["slug"] = "only", ["heading"] = "Only", ["publishedOn"] = "2027-01-01", ["author"] = docsAuthor } });
                await api.CreateAndPublishAsync(new JsonObject { ["type"] = "article", ["site"] = localized, ["parent"] = only, ["fields"] = new JsonObject { ["slug"] = "deep", ["heading"] = "Deep", ["publishedOn"] = "2027-01-01", ["author"] = docsAuthor } });
                articleFields["related"] = new JsonObject { ["id"] = only };
                articleFields["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = only };
            }
            var article = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "article", ["site"] = localized, ["parent"] = docsRoot, ["fields"] = articleFields });
            var nbFields = new JsonObject { ["heading"] = "X nb", ["slug"] = "x" };
            if (hosts)
            {
                nbFields["callToAction"] = articleFields["callToAction"]!.DeepClone();
            }
            await api.AddAndPublishLocaleAsync(article, "nb", nbFields);
            // A source in fallback (en only) referencing the target (live in both locales, and drafted in the
            // changesets): reading it in nb resolves the target in nb, in the preview stack and once published alike.
            var source = await api.CreateAndPublishAsync(new JsonObject
            {
                ["type"] = "article", ["site"] = localized, ["parent"] = docsRoot,
                ["fields"] = new JsonObject
                {
                    ["slug"] = "source", ["heading"] = "Source", ["publishedOn"] = "2027-01-01", ["author"] = docsAuthor,
                    ["related"] = new JsonObject { ["id"] = article },
                    ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = article },
                    ["body"] = LinkBody(article),
                },
            });
            var changesets = new List<string>();
            foreach (var title in new[] { "Lower", "Upper" })
            {
                changesets.Add((string)(await api.SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = title }, HttpStatusCode.Created))["id"]!);
            }
            // Pages a changeset restores are deleted first (a shared draft of the summary left over, maybe).
            var deletedFirst = program.Changes.OfType<RestorePage>().Select(r => r.Page).ToHashSet();
            foreach (var restore in program.Changes.OfType<RestorePage>())
            {
                if (restore.Leftover)
                {
                    await api.SendAsync(HttpMethod.Patch, $"entries/{pages[restore.Page]}", new JsonObject { ["set"] = new JsonObject { ["summary"] = $"Left over {restore.Page}" } }, HttpStatusCode.OK);
                }
                await api.SendAsync(HttpMethod.Post, $"entries/{pages[restore.Page]}/delete", null, HttpStatusCode.OK);
            }
            var newAuthor = (string)(await api.SendAsync(HttpMethod.Post, "entries",
                new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Per" } }, HttpStatusCode.Created))["entry"]!["id"]!;
            var newAuthorInNb = false;
            var sharedDrafts = new HashSet<string> { newAuthor };
            // Published last: the settings may point to a new page, and a story needs its mount.
            var (repoints, stories) = (false, new List<string>());
            var fresh = 0;
            var created = new List<(int Layer, string Id)>();
            // The pages each changeset has moved so far (always under another page, never to the top level).
            var moved = new HashSet<(int Layer, int Page)>();
            // How many new pages of the shared drafts are above each of them.
            var depths = new Dictionary<string, int>();
            // A new page the layer sees: its own, or the shared drafts'.
            string? Seen(int layer, int pick) => created.Where(c => c.Layer == 0 || c.Layer == layer).ToList() is { Count: > 0 } seen ? seen[pick % seen.Count].Id : null;
            foreach (var change in program.Changes)
            {
                switch (change)
                {
                    case SetField set:
                    {
                        var value = set.Field switch
                        {
                            "readingMinutes" => (JsonNode)set.Value,
                            "summary" => set.Value % 4 == 0 ? null! : $"Summary {set.Value}",
                            _ => $"page-{set.Page}-v{set.Value}",
                        };
                        var body = new JsonObject { ["set"] = new JsonObject { [set.Field] = value?.DeepClone() } };
                        if (set.Layer > 0)
                        {
                            body["changeset"] = changesets[set.Layer - 1];
                        }
                        else
                        {
                            sharedDrafts.Add(pages[set.Page]);
                        }
                        await api.SendAsync(HttpMethod.Patch, $"entries/{pages[set.Page]}", body, HttpStatusCode.OK);
                        break;
                    }
                    case NewPage added:
                    {
                        var body = new JsonObject
                        {
                            ["type"] = "landingPage", ["site"] = "main", ["parent"] = added.Parent < 0 ? root : pages[added.Parent],
                            ["fields"] = new JsonObject { ["slug"] = $"new-{fresh}", ["heading"] = $"New {fresh}", ["publishedOn"] = "2027-02-01", ["readingMinutes"] = added.Minutes },
                        };
                        fresh++;
                        if (added.Layer > 0)
                        {
                            body["changeset"] = changesets[added.Layer - 1];
                            if (added.After >= 0 && added.Parent < 0)
                            {
                                body["after"] = pages[added.After == 0 ? 0 : new[] { 2, 1, 0 }.First(p => !deletedFirst.Contains(p) && !moved.Contains((added.Layer, p)))];
                            }
                        }
                        var id = (string)(await api.SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
                        created.Add((added.Layer, id));
                        if (added.Layer == 0)
                        {
                            sharedDrafts.Add(id);
                        }
                        break;
                    }
                    case NewBelow added when Seen(added.Layer, added.Under) is { } under:
                    {
                        var body = new JsonObject
                        {
                            ["type"] = "landingPage", ["site"] = "main", ["parent"] = under,
                            ["fields"] = new JsonObject { ["slug"] = $"new-{fresh}", ["heading"] = $"New {fresh}", ["publishedOn"] = "2027-02-01" },
                        };
                        fresh++;
                        if (added.Layer > 0)
                        {
                            body["changeset"] = changesets[added.Layer - 1];
                        }
                        var id = (string)(await api.SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
                        created.Add((added.Layer, id));
                        if (added.Layer == 0)
                        {
                            sharedDrafts.Add(id);
                            depths[id] = depths.GetValueOrDefault(under) + 1;
                        }
                        break;
                    }
                    case MovePage move when (move.Target < Pages ? pages[move.Target] : Seen(0, move.Target - Pages)) is { } target:
                        await api.SendAsync(HttpMethod.Post, $"entries/{pages[move.Page]}/move",
                            new JsonObject { ["changeset"] = changesets[move.Layer - 1], ["parent"] = target }, HttpStatusCode.OK);
                        moved.Add((move.Layer, move.Page));
                        break;
                    case PointMount mount when (mount.Target < Pages ? pages[mount.Target] : Seen(mount.Layer, mount.Target - Pages)) is { } target:
                    {
                        var body = new JsonObject { ["set"] = new JsonObject { ["newsPage"] = target } };
                        if (mount.Layer > 0)
                        {
                            body["changeset"] = changesets[mount.Layer - 1];
                        }
                        repoints |= mount.Layer == 0;
                        await api.SendAsync(HttpMethod.Patch, $"entries/{settings}", body, HttpStatusCode.OK);
                        break;
                    }
                    case NewStory story:
                    {
                        var body = Story($"story-{fresh++}");
                        if (story.Layer > 0)
                        {
                            body["changeset"] = changesets[story.Layer - 1];
                        }
                        var id = (string)(await api.SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
                        if (story.Layer == 0)
                        {
                            stories.Add(id);
                        }
                        break;
                    }
                    case Unpublish down:
                        await api.SendAsync(HttpMethod.Post, $"entries/{pages[down.Page]}/unpublish", new JsonObject { ["changeset"] = changesets[down.Layer - 1] }, HttpStatusCode.OK);
                        break;
                    case Delete gone:
                        await api.SendAsync(HttpMethod.Post, $"entries/{pages[gone.Page]}/delete", new JsonObject { ["changeset"] = changesets[gone.Layer - 1] }, HttpStatusCode.OK);
                        break;
                    case RestorePage back:
                        await api.SendAsync(HttpMethod.Post, $"entries/{pages[back.Page]}/restore", new JsonObject { ["changeset"] = changesets[back.Layer - 1] }, HttpStatusCode.OK);
                        break;
                    case SetArticle set:
                    {
                        var body = new JsonObject
                        {
                            ["locale"] = set.Part == "invariant" ? "en" : set.Part,
                            ["set"] = set.Part == "invariant"
                                ? new JsonObject { ["publishedOn"] = new DateOnly(2027, 2, 1).AddDays(set.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                                : new JsonObject { ["heading"] = $"X {set.Part} {set.Value}" },
                        };
                        if (set.Layer > 0)
                        {
                            body["changeset"] = changesets[set.Layer - 1];
                        }
                        else
                        {
                            sharedDrafts.Add(article);
                        }
                        await api.SendAsync(HttpMethod.Patch, $"entries/{article}", body, HttpStatusCode.OK);
                        break;
                    }
                    case SetAuthor set:
                    {
                        var fields = new JsonObject { [set.Part == "invariant" ? "handle" : "bio"] = $"{set.Part}-{set.Value}" };
                        var adds = set.Part == "nb" && !newAuthorInNb;
                        var body = new JsonObject { ["locale"] = set.Part == "invariant" ? "en" : set.Part, [adds ? "fields" : "set"] = fields };
                        if (set.Layer > 0)
                        {
                            body["changeset"] = changesets[set.Layer - 1];
                        }
                        newAuthorInNb |= adds;
                        await (adds ? api.SendAsync(HttpMethod.Post, $"entries/{newAuthor}/locales", body, HttpStatusCode.Created)
                            : api.SendAsync(HttpMethod.Patch, $"entries/{newAuthor}", body, HttpStatusCode.OK));
                        break;
                    }
                    case UnpublishArticle down:
                    {
                        var body = new JsonObject { ["changeset"] = changesets[down.Layer - 1] };
                        if (down.Locale is not null)
                        {
                            body["locales"] = new JsonArray(down.Locale);
                        }
                        await api.SendAsync(HttpMethod.Post, $"entries/{article}/unpublish", body, HttpStatusCode.OK);
                        break;
                    }
                }
            }

            // The last changeset changes a published page, so its version overlay stores a document (the startup
            // sort-key invariant checks every stored overlay's key).
            await api.SendAsync(HttpMethod.Patch, $"entries/{root}", new JsonObject
            {
                ["changeset"] = changesets[1],
                ["set"] = new JsonObject { ["heading"] = "Home after" },
            }, HttpStatusCode.OK);

            var token = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens",
                new JsonObject { ["site"] = "main", ["shared"] = true, ["changesets"] = new JsonArray([.. changesets.Select(c => (JsonNode)c)]) }, HttpStatusCode.Created))["secret"]!;
            var preview = await ReadSiteAsync(api, token);
            var docsToken = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens",
                new JsonObject { ["site"] = localized, ["shared"] = true, ["changesets"] = new JsonArray([.. changesets.Select(c => (JsonNode)c)]) }, HttpStatusCode.Created))["secret"]!;
            await ReadLocalizedAsync(api, localized, source, docsToken, preview);

            // Parents before what is below them, and siblings in the order a stack places them.
            foreach (var id in sharedDrafts.OrderBy(d => depths.GetValueOrDefault(d)).ThenBy(d => d, StringComparer.Ordinal)
                .Concat(repoints ? [settings] : []).Concat(stories))
            {
                await api.SendAsync(HttpMethod.Post, $"entries/{id}/publish", null, HttpStatusCode.OK);
            }
            await api.SendAsync(HttpMethod.Post, $"changesets/{changesets[0]}/publish", null, HttpStatusCode.OK);
            // The site as it was just before the upper changeset published: what its version overlay's before side reads.
            var beforeUpper = await ReadSiteAsync(api, null);
            await ReadLocalizedAsync(api, localized, source, null, beforeUpper);
            await api.SendAsync(HttpMethod.Post, $"changesets/{changesets[1]}/publish", null, HttpStatusCode.OK);
            var published = await ReadSiteAsync(api, null);
            await ReadLocalizedAsync(api, localized, source, null, published);

            // A version overlay (M24-B, ADR 0037) of the changeset published last: its after side reads as published, and its
            // before side as the site did before it published, while nothing has published since. Pages answer at today's
            // paths on both sides, so the before side is exact only when the changeset renamed and moved no page, nor the stories' mount.
            foreach (var side in new[] { "after", "before" })
            {
                if (side == "before" && program.Changes.Any(c => c is SetField { Layer: 2, Field: "slug" } or MovePage { Layer: 2 } or PointMount { Layer: 2 }))
                {
                    continue;
                }
                var versions = new JsonObject { ["changeset"] = changesets[1], ["side"] = side };
                var mainToken = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = "main", ["versions"] = versions.DeepClone() }, HttpStatusCode.Created))["secret"]!;
                var overlaid = await ReadSiteAsync(api, mainToken);
                var localizedToken = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = localized, ["versions"] = versions.DeepClone() }, HttpStatusCode.Created))["secret"]!;
                await ReadLocalizedAsync(api, localized, source, localizedToken, overlaid);
                var expected = side == "after" ? published : beforeUpper;
                Assert.True(overlaid.Count == expected.Count, $"{side}: reads differ: {string.Join(", ", overlaid.Keys.Except(expected.Keys))} | {string.Join(", ", expected.Keys.Except(overlaid.Keys))}");
                foreach (var (name, value) in overlaid)
                {
                    Assert.True(JsonNode.DeepEquals(value, expected[name]), $"{side} {name}:\noverlay  {value?.ToJsonString()}\nexpected {expected[name]?.ToJsonString()}");
                }
            }
            await Invariants.CheckSortKeysAsync(host.ConnectionString);
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var command = connection.Command("SELECT count(*) FROM aronia.overlay_documents");
                Assert.True((long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))! > 0, "The version overlays stored no documents to check.");
            }
            if (hosts)
            {
                // Not only the same: on nb's host, the en-only page is nb's fallback route, and so are the breadcrumbs.
                if (published["hosts path=/x&locale=nb&select=heading,publishedOn,related,callToAction"] is JsonObject { } nb)
                {
                    Assert.Equal("""{"title":"Only","url":"/only","locale":"nb"}""", nb["entry"]!["fields"]!["related"]!["sys"]!.ToJsonString());
                    Assert.Equal("nb", (string?)nb["entry"]!["fields"]!["callToAction"]!["locale"]);
                }
                var deep = published["hosts path=/only/deep&locale=nb&select=heading"]!;
                Assert.Equal("""[{"url":"/","locale":"nb"},{"url":"/only","locale":"nb"}]""",
                    new JsonArray([.. deep["breadcrumbs"]!.AsArray().Select(c => (JsonNode)new JsonObject { ["url"] = c!["sys"]!["url"]!.DeepClone(), ["locale"] = c["sys"]!["locale"]!.DeepClone() })]).ToJsonString());
            }
            // Siblings never share a sort key (finding 21), and the tree index follows the placements, the article's
            // second locale and the deleted and restored pages included.
            Assert.False(await TiedSiblingsAsync(host), "Two siblings share a sort key.");
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var command = connection.Command(Invariants.TreeColumnsSql);
                Assert.Equal(0L, (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
            }

            Assert.True(preview.Count == published.Count, "Reads differ in number");
            foreach (var (name, value) in preview)
            {
                Assert.True(JsonNode.DeepEquals(value, published[name]), $"{name}:\npreview   {value?.ToJsonString()}\npublished {published[name]?.ToJsonString()}");
            }
        }, seed: Seed, iter: programs, threads: 1, print: p => string.Join(",", p.Minutes) + " | " + string.Join("; ", p.Changes.Select(c => c.ToString()))));
    }

    private static JsonObject Story(string slug) => new()
    {
        ["type"] = "story", ["site"] = "main",
        ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" },
    };

    /// <summary>Rich text with one internal link to an entry.</summary>
    private static JsonObject LinkBody(string target) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "the target", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    /// <summary>
    /// What a front end reads of the site, minus what only a publish sets (version, status, publish times): a sorted and
    /// a filtered listing (paged), the routes, each route resolved, and the tree.
    /// </summary>
    private static async Task<Dictionary<string, JsonNode?>> ReadSiteAsync(Api api, string? token)
    {
        var reads = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        reads["sorted"] = await PagedAsync(api, "entries?site=main&type=landingPage&sort=readingMinutes,title&select=heading,slug,readingMinutes,summary&limit=2", token);
        reads["filtered"] = await PagedAsync(api, "entries?site=main&type=landingPage&where[readingMinutes][gte]=30&sort=-readingMinutes&select=heading,readingMinutes&limit=3", token);
        reads["summaries"] = await PagedAsync(api, "entries?site=main&type=landingPage&where[summary][exists]=true&sort=summary&select=summary&limit=2", token);
        reads["summaries desc"] = await PagedAsync(api, "entries?site=main&type=landingPage&sort=-summary&select=summary,slug&limit=2", token);
        reads["summaries,title"] = await PagedAsync(api, "entries?site=main&type=landingPage&sort=summary,title&select=summary,slug&limit=2", token);
        // Offset pages, one within the listing and one past its end, with the unchanged total.
        reads["offset page"] = Strip(await api.QueryAsync("entries?site=main&type=landingPage&sort=readingMinutes,title&select=heading,slug,readingMinutes,summary&limit=1&offset=1&count=exact", token));
        reads["offset past end"] = Strip(await api.QueryAsync("entries?site=main&type=landingPage&sort=readingMinutes,title&select=heading,slug,readingMinutes,summary&limit=2&offset=100&count=exact", token));
        // The counts of the pages' values, with and without a filter.
        reads["counts"] = Strip(await api.QueryAsync("entries/counts?site=main&type=landingPage&by=status", token));
        reads["filtered counts"] = Strip(await api.QueryAsync("entries/counts?site=main&type=landingPage&by=featured&where[readingMinutes][gte]=30", token));
        var routes = await PagedAsync(api, "sites/main/routes?limit=3", token);
        reads["routes"] = new JsonArray([.. routes.Select(r => (JsonNode)new JsonObject { ["path"] = r!["path"]!.DeepClone(), ["id"] = r["id"]!.DeepClone() })]);
        // The routed pages again by id, and how many there are, as a front end reads a tree's pages whole.
        var ids = routes.Select(r => (string)r!["id"]!).Distinct().Take(100).ToList();
        if (ids.Count > 0)
        {
            reads["by id"] = await PagedAsync(api, $"entries?site=main&type=landingPage&where[id][in]={string.Join(",", ids)}&sort=title&select=heading,slug&limit=2", token);
            reads["count"] = (await api.QueryAsync($"entries?site=main&type=landingPage&where[id][nin]={ids[0]}&count=exact&limit=1", token))["total"]?.DeepClone();
        }
        foreach (var route in routes)
        {
            var path = (string)route!["path"]!;
            // A story has only the first two of a page's fields.
            var resolved = await api.QueryAsync($"sites/main/resolve?path={Uri.EscapeDataString(path)}&select=heading,slug" + (path.Contains("/2027/", StringComparison.Ordinal) ? "" : ",readingMinutes,summary"), token);
            reads["resolve " + path] = Strip(resolved);
        }
        // The tree, two levels in one page and the whole of it three to a page (pages, depths, parents and hasChildren).
        reads["tree"] = Strip(await api.QueryAsync("sites/main/tree?depth=2&select=heading,slug", token));
        reads["whole tree"] = await PagedAsync(api, "sites/main/tree?select=sys&limit=3", token);
        return reads;
    }

    /// <summary>
    /// The localized article as its site serves it in each locale (its status when it isn't served): in docs by its
    /// prefixed paths, in hosts by its one path with each locale, with its reference and link to the en-only page, and
    /// that page's child with its breadcrumbs. And the shared authors in each locale.
    /// </summary>
    private static async Task ReadLocalizedAsync(Api api, string site, string source, string? token, Dictionary<string, JsonNode?> reads)
    {
        string[] queries = site == "hosts"
            ? ["path=/x&locale=en&select=heading,publishedOn,related,callToAction", "path=/x&locale=nb&select=heading,publishedOn,related,callToAction",
               "path=/only/deep&locale=en&select=heading", "path=/only/deep&locale=nb&select=heading",
               "path=/source&locale=nb&select=heading,related{heading,slug},callToAction,body"]
            : ["path=/en/x&select=heading,publishedOn", "path=/nb/x&select=heading,publishedOn"];
        foreach (var query in queries)
        {
            var (status, json) = await api.QueryStatusAsync($"sites/{site}/resolve?{query}", token);
            reads[site + " " + query] = status == HttpStatusCode.OK ? Strip(json) : JsonValue.Create((int)status);
        }
        reads[$"{site} source nb"] = Strip(await api.QueryAsync(
            $"entries/{source}?site={site}&locale=nb&select=" + Uri.EscapeDataString("heading,related{heading,slug},callToAction,body"), token));
        foreach (var locale in new[] { "en", "nb" })
        {
            reads[$"{site} authors {locale}"] = await PagedAsync(api, $"entries?site={site}&type=author&locale={locale}&sort=title&select=name,handle,bio", token);
        }
    }

    /// <summary>Whether two published siblings share a sort key.</summary>
    private static async Task<bool> TiedSiblingsAsync(AroniaTestHost host)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            "SELECT EXISTS (SELECT 1 FROM aronia.published_documents WHERE sort_key IS NOT NULL GROUP BY site_id, locale, parent_id, sort_key HAVING count(*) > 1)");
        return Convert.ToBoolean(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<JsonArray> PagedAsync(Api api, string url, string? token)
    {
        var items = new JsonArray();
        string? cursor = null;
        do
        {
            var page = await api.QueryAsync(url + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), token);
            foreach (var item in page["items"]!.AsArray())
            {
                items.Add(Strip(item));
            }
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        return items;
    }

    /// <summary>Drops what a publish sets and a preview can't know (version, status, publish and update times) and the cache metadata.</summary>
    private static JsonNode? Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    if (key is "meta" or "version" or "status" or "publishedAt" or "firstPublishedAt" or "updatedAt" or "lastModified")
                    {
                        continue;
                    }
                    copy[key] = Strip(value);
                }
                return copy;
            }
            case JsonArray array:
                return new JsonArray([.. array.Select(Strip)]);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>The two APIs over HTTP, failing loudly on an unexpected status.</summary>
    private sealed class Api(AroniaTestHost host)
    {
        public async Task<JsonObject> SendAsync(HttpMethod method, string url, JsonNode? body, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
            }
            var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{method} {url} {body?.ToJsonString()}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject();
        }

        public Task<JsonObject> AuthoringAsync(string url) => SendAsync(HttpMethod.Get, url, null, HttpStatusCode.OK);

        public async Task<string> CreateAndPublishAsync(JsonObject body)
        {
            var id = (string)(await SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
            await SendAsync(HttpMethod.Post, $"entries/{id}/publish", null, HttpStatusCode.OK);
            return id;
        }

        public async Task AddAndPublishLocaleAsync(string id, string locale, JsonObject fields)
        {
            await SendAsync(HttpMethod.Post, $"entries/{id}/locales", new JsonObject { ["locale"] = locale, ["fields"] = fields }, HttpStatusCode.Created);
            await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray(locale) }, HttpStatusCode.OK);
        }

        public async Task<(HttpStatusCode Status, JsonObject Json)> QueryStatusAsync(string url, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            var response = await host.Query.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"GET {url}: {(int)response.StatusCode} {text}");
            return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
        }

        public async Task<JsonObject> QueryAsync(string url, string? token = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            var response = await host.Query.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url}{(token is null ? "" : " (preview)")}: {(int)response.StatusCode} {text}");
            return JsonNode.Parse(text)!.AsObject();
        }
    }
}
