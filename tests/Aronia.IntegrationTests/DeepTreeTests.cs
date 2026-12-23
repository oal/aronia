using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Trees and paths from before there were limits (docs/spec/03-content-model.md#routes): what is there already can be edited, moved up and
/// taken down, a schema plan reroutes it, and only a change that puts a page past a limit and further than it was is refused.
/// </summary>
public sealed class DeepTreeTests
{
    private const string Older = "Older";

    /// <summary>A page as the test knows it: where it is, and its slug.</summary>
    private sealed class Page(string id, Page? parent, string slug)
    {
        public string Id { get; } = id;
        public Page? Parent { get; set; } = parent;
        public string Slug { get; set; } = slug;
        public int Depth => Parent is null ? 0 : Parent.Depth + 1;
        public string Path => Parent is null ? "/" : (Parent.Parent is null ? "" : Parent.Path) + "/" + Slug;
        public bool IsUnder(Page other) => this == other || (Parent?.IsUnder(other) ?? false);
    }

    private static string Slug(string name, int length) => name.PadRight(length, 'x');

    /// <summary>
    /// A chain of pages far past a limit: two that are within it, the second put at the end of the first in the database, and a
    /// host started over it whose schema plan reroutes the whole site.
    /// </summary>
    private static async Task<(AroniaTestHost Host, List<Page> Pages)> StartAsync(int first, int second, int slug)
    {
        var host = await Hosts.StartAsync();
        var steps = new JsonArray();
        void Add(string key, string? parent) => steps.Add((JsonNode)new JsonObject
        {
            ["create"] = "landingPage", ["key"] = key, ["site"] = "main", ["parent"] = parent is null ? null : new JsonObject { ["$key"] = parent },
            ["fields"] = new JsonObject { ["slug"] = Slug(key, slug), ["heading"] = Older, ["publishedOn"] = "2027-03-01" },
        });
        Add("home", null);
        for (var i = 1; i <= first; i++)
        {
            Add($"a{i}", i == 1 ? "home" : $"a{i - 1}");
        }
        for (var i = 1; i <= second; i++)
        {
            Add($"b{i}", i == 1 ? "home" : $"b{i - 1}");
        }
        var applied = (await host.Authoring.PostConfirmed("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = "8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["changeset"] = new JsonObject { ["title"] = "Pages" }, ["steps"] = steps, ["publish"] = true,
            },
        })).Expect(HttpStatusCode.OK).Json;
        var ids = applied["steps"]!.AsArray().Select(s => (string)s!["entry"]!).ToList();
        var pages = new List<Page> { new(ids[0], null, Slug("home", slug)) };
        for (var i = 1; i < ids.Count; i++)
        {
            pages.Add(new Page(ids[i], pages[i - 1], Slug(i <= first ? $"a{i}" : $"b{i - first}", slug)));
        }

        await PutUnderAsync(host, pages[first + 1].Id, pages[first].Id);
        host = await RerouteAsync(host, "main");
        Assert.Equal(pages[^1].Id, await EntryAtAsync(host, pages[^1].Path));
        return (host, pages);
    }

    /// <summary>Puts a published page, with those below it, under another in the database, where nothing asks how deep it gets.</summary>
    internal static async Task PutUnderAsync(AroniaTestHost host, string page, string parent)
    {
        var from = await Database.ScalarTextAsync(host, "SELECT tree_path FROM aronia.placements WHERE entry_id = $1::uuid", page);
        var to = await Database.ScalarTextAsync(host, "SELECT tree_path FROM aronia.placements WHERE entry_id = $1::uuid", parent) + "/" + page;
        await Database.ExecuteAsync(host, "UPDATE aronia.placements SET tree_path = $1::text || substr(tree_path, length($2::text) + 1) WHERE tree_path LIKE $2::text || '%'", to, from!);
        await Database.ExecuteAsync(host, "UPDATE aronia.placements SET parent_id = $1::uuid WHERE entry_id = $2::uuid", parent, page);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET parent_id = $1::uuid WHERE entry_id = $2::uuid", parent, page);
    }

    /// <summary>A host started over the database, whose schema plan works a site's routes out again.</summary>
    private static async Task<AroniaTestHost> RerouteAsync(AroniaTestHost host, string site)
    {
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            var applied = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == site)!;
            applied["urlStrategy"] = (string?)applied["urlStrategy"] == "localePrefix" ? "localePrefixExceptDefault" : "localePrefix";
        });
        return await host.RestartAsync();
    }

    /// <summary>The page a path leads to: as a visitor finds it, or as stored where the path is longer than one that is looked up at all.</summary>
    private static async Task<string?> EntryAtAsync(AroniaTestHost host, string path) => path.Length <= RoutePaths.MaxBytes
        ? await Routes.EntryAtAsync(host, path)
        : await Database.ScalarTextAsync(host, "SELECT entry_id::text FROM aronia.routes WHERE kind = 'canonical' AND path = $1", path);

    /// <summary>70 levels: Postgres couldn't index the place of a page much deeper.</summary>
    private static Task<(AroniaTestHost Host, List<Page> Pages)> DeepAsync() => StartAsync(first: 40, second: 30, slug: 3);

    /// <summary>24 levels, 2,425 bytes.</summary>
    private static Task<(AroniaTestHost Host, List<Page> Pages)> LongAsync() => StartAsync(first: 12, second: 12, slug: 100);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pages_past_a_limit_are_edited_moved_up_and_taken_down(bool deep)
    {
        var (host, pages) = await (deep ? DeepAsync() : LongAsync());
        await using var _ = host;
        var last = pages[^1];

        // Its text, and its own slug, no longer than it was.
        (await Cs.PatchAsync(host, last.Id, null, new JsonObject { ["heading"] = "Newer", ["slug"] = last.Slug = Slug("z", last.Slug.Length) })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, last.Id);
        Assert.Equal(last.Id, await EntryAtAsync(host, last.Path));

        // The slug of a page far above it.
        (await Routes.SlugAsync(host, pages[2].Id, pages[2].Slug = Slug("y", pages[2].Slug.Length))).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, pages[2].Id);
        Assert.Equal(last.Id, await EntryAtAsync(host, last.Path));

        // In a changeset too, whose view of it is read all the way up.
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, last.Id, changeset, new JsonObject { ["heading"] = "Newest" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"sites/main/tree?root={last.Id}&changeset={changeset}")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        // A section one level up: still past the limit, less far. Then the last page alone, all the way.
        var section = pages[pages.Count / 2];
        (await Routes.MoveAsync(host, section.Id, new JsonObject { ["parent"] = (section.Parent = section.Parent!.Parent!).Id })).Expect(HttpStatusCode.OK);
        Assert.Equal(last.Id, await EntryAtAsync(host, last.Path));
        var before = pages[^2];
        (await host.Authoring.PostConfirmed($"entries/{last.Id}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, last.Id);
        (await Routes.MoveAsync(host, last.Id, new JsonObject { ["parent"] = (last.Parent = pages[1]).Id })).Expect(HttpStatusCode.OK);
        Assert.Equal(last.Id, await EntryAtAsync(host, last.Path));

        (await host.Authoring.PostConfirmed($"entries/{before.Id}/delete", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Null(await EntryAtAsync(host, before.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_page_goes_further_past_a_limit(bool deep)
    {
        var (host, pages) = await (deep ? DeepAsync() : LongAsync());
        await using var _ = host;
        var reason = deep ? "treeTooDeep" : "pathTooLong";
        if (deep)
        {
            (await host.Authoring.PostJson("entries", Entries.LandingPage("more", site: "main", parent: pages[^1].Id))).Problem(HttpStatusCode.UnprocessableEntity, "validation", reason);
        }
        else
        {
            (await Routes.SlugAsync(host, pages[2].Id, Slug("y", 101))).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{pages[2].Id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", reason);
        }
        // A section one level down.
        var beside = await Routes.PageAsync(host, "beside", pages[0].Id);
        var further = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(Slug("further", pages[1].Slug.Length), site: "main", parent: beside));
        (await Routes.MoveAsync(host, pages[2].Id, new JsonObject { ["parent"] = further })).Problem(HttpStatusCode.UnprocessableEntity, "validation", reason);
    }

    [Fact]
    public async Task A_page_past_the_limit_that_a_changeset_moved_up_goes_back_in_it()
    {
        var (host, pages) = await DeepAsync();
        await using var _ = host;
        var page = pages[^2];
        var changeset = await Cs.CreateAsync(host);
        Task<Reply> Move(Page to) => Routes.MoveAsync(host, page.Id, new JsonObject { ["parent"] = to.Id, ["changeset"] = changeset });
        (await Move(pages[1])).Expect(HttpStatusCode.OK);
        // Not deeper than it is published, though deeper than the changeset has it; back again; and to its place.
        (await Move(pages[^4])).Expect(HttpStatusCode.OK);
        (await Move(pages[1])).Expect(HttpStatusCode.OK);
        (await Move(page.Parent!)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(pages[^1].Id, await EntryAtAsync(host, pages[^1].Path));

        // One that is published further up doesn't go as deep.
        changeset = await Cs.CreateAsync(host);
        page = pages[^6];
        (await Move(pages[1])).Expect(HttpStatusCode.OK);
        (await Move(page.Parent!)).Expect(HttpStatusCode.OK);
        page = pages[2];
        (await Move(pages[0])).Expect(HttpStatusCode.OK);
        page = new Page(await Routes.PageAsync(host, "beside", pages[0].Id), pages[0], "beside");
        (await Move(pages[^2])).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
    }

    [Fact]
    public async Task A_locale_of_a_page_whose_path_is_too_long_is_taken_down_and_published_again_with_fallback_routing()
    {
        var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        async Task<string> PageAsync(string slug, string? parent)
        {
            var id = await Entries.CreateAndPublishAsync(host, Entries.Article(slug, "Heading", author, parent).With("site", "redirecting"));
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Overskrift" } })).Expect(HttpStatusCode.Created);
            await Routes.PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") });
            return id;
        }
        var root = await PageAsync("home", null);
        var above = await PageAsync(Slug("a", 1100), root);
        var page = await PageAsync(Slug("b", 1100), root);
        await PutUnderAsync(host, page, above);
        host = await RerouteAsync(host, "redirecting");
        await using var _ = host;
        Task<string?> KindAsync() => Database.ScalarTextAsync(host, "SELECT kind FROM aronia.routes WHERE entry_id = $1::uuid AND locale = 'nb' AND kind IN ('canonical', 'fallback') AND length(path) > 2100", page);
        Assert.Equal("canonical", await KindAsync());

        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Equal("fallback", await KindAsync());
        await Routes.PublishAsync(host, page, new JsonObject { ["locales"] = new JsonArray("nb") });
        Assert.Equal("canonical", await KindAsync());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public async Task Random_moves_and_renames_are_refused_exactly_when_they_take_a_page_further_past_a_limit(int seed, bool deep)
    {
        var (host, pages) = await (deep ? DeepAsync() : LongAsync());
        await using var _ = host;
        var random = new Random(seed);
        for (var step = 0; step < 20; step++)
        {
            var page = pages[random.Next(1, pages.Count)];
            var below = pages.Where(p => p.IsUnder(page)).ToList();
            var was = below.ToDictionary(p => p, p => (p.Depth, Bytes: p.Path.Length));
            var (parent, slug) = (page.Parent, page.Slug);
            var move = random.Next(3) > 0;
            if (move)
            {
                var others = pages.Except(below).ToList();
                page.Parent = others[random.Next(others.Count)];
            }
            else
            {
                page.Slug = Slug($"s{step}", Math.Max(4, page.Slug.Length + random.Next(-20, 21)));
            }
            var tooDeep = below.Any(p => p.Depth > RoutePaths.MaxDepth && p.Depth > was[p].Depth);
            var tooLong = below.Any(p => p.Path.Length > RoutePaths.MaxBytes && p.Path.Length > was[p].Bytes);

            Reply reply;
            string? changeset = random.Next(2) == 0 ? await Cs.CreateAsync(host) : null;
            if (move)
            {
                reply = await Routes.MoveAsync(host, page.Id, changeset is null ? new JsonObject { ["parent"] = page.Parent!.Id } : new JsonObject { ["parent"] = page.Parent!.Id, ["changeset"] = changeset });
            }
            else
            {
                (await Routes.SlugAsync(host, page.Id, page.Slug, changeset)).Expect(HttpStatusCode.OK);
                reply = changeset is null ? await host.Authoring.PostJson($"entries/{page.Id}/publish") : (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK);
            }
            if (changeset is not null && reply.Status == HttpStatusCode.OK)
            {
                // The changeset's tree and a preview of it, read from the deepest page, whatever comes of publishing it.
                var deepest = pages.MaxBy(p => p.Depth)!;
                (await host.Authoring.GetJson($"sites/main/tree?root={deepest.Id}&changeset={changeset}")).Expect(HttpStatusCode.OK);
                var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
                (await host.Query.GetJson($"entries?site=main&where[ancestor]={pages[0].Id}&limit=5", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
                reply = await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject());
            }
            var what = $"step {step}: {(move ? "move" : "rename")} {page.Id}{(changeset is null ? "" : " in a changeset")}";
            if (tooDeep || tooLong)
            {
                Assert.True(reply.Status == HttpStatusCode.UnprocessableEntity, $"{what}: {reply.Status} {reply.Body?.ToJsonString()}");
                Assert.Contains((string?)reply.Json["reason"], tooDeep ? tooLong ? ["treeTooDeep", "pathTooLong"] : ["treeTooDeep"] : new[] { "pathTooLong" });
                (page.Parent, page.Slug) = (parent, slug);
                if (!move && changeset is null)
                {
                    (await Routes.SlugAsync(host, page.Id, slug)).Expect(HttpStatusCode.OK);
                }
            }
            else
            {
                Assert.True(reply.Status == HttpStatusCode.OK, $"{what}: {reply.Status} {reply.Body?.ToJsonString()}");
            }
            foreach (var at in below)
            {
                Assert.True(at.Id == await EntryAtAsync(host, at.Path), $"{what}: {at.Id} isn't at {at.Path}");
            }
        }
    }
}
