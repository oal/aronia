using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Media.NetVips;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The admin's reads and draft operations (M11-C, docs/spec/13-admin.md#new-operations-and-model-attributes): sites.tree,
/// entries.search, entries.duplicate, entries.diff, entries.events, drafts.list, drafts.discard, changesets.addEntry with
/// move, and uploads.file; and the verifier's M11-B findings on the core side (names, agent changeset titles,
/// changesets.list by publish time, editedBy as a range, the find keys' site refresh).
/// </summary>
public sealed partial class AdminReadsTests : IDisposable
{
    private const string Editor = "editor@example.com";
    private const string Viewer = "viewer@example.com";

    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-admin-reads-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Viewer}:Roles:0"] = "viewer",
        };
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips().AddIdentity(),
            configuration: settings);
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user, params string[] scopes) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, scopes.Length == 0 ? ["admin"] : scopes, Ct));

    private static List<string?> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["id"])];

    // sites.tree

    /// <summary>Every page of a walk, following next; returns (id, depth, hasChildren, moved) per page and the pages read.</summary>
    private static async Task<(List<(string Id, int Depth, bool Children, bool Moved)> Nodes, int Pages)> WalkAsync(AroniaTestHost host, string query)
    {
        var nodes = new List<(string, int, bool, bool)>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"sites/main/tree?{query}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            nodes.AddRange(page["items"]!.AsArray().Select(n => ((string)n!["id"]!, (int)n["depth"]!, (bool)n["hasChildren"]!, (bool)n["moved"]!)));
            cursor = (string?)page["next"];
            pages++;
            Assert.True(pages < 50, "the pages don't end");
        }
        while (cursor is not null);
        return (nodes, pages);
    }

    [Fact]
    public async Task Entries_find_lists_the_pages_right_under_one_as_the_tree_has_them()
    {
        await using var host = await StartAsync();
        Task<string> PageAsync(string slug, string title, string? parent, bool publish = true)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            var page = Entries.LandingPage(slug, title, site: "main", parent: parent);
            return publish ? Entries.CreateAndPublishAsync(host, page) : Entries.CreateAsync(host, page);
        }
        var home = await PageAsync("home", "Home", null);
        var a = await PageAsync("a", "Åse", home);
        var a1 = await PageAsync("a1", "A1", a);
        var b = await PageAsync("b", "Bread", home);
        var c = await PageAsync("c", "Cake", home, publish: false);
        var d = await PageAsync("d", "Dill", home);
        await PageAsync("c1", "C1", c, publish: false);
        (await host.Authoring.PostJson($"entries/{d}/unpublish")).Expect(HttpStatusCode.OK);
        var gone = await PageAsync("gone", "Gone", home);
        (await host.Authoring.PostJson($"entries/{gone}/delete")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, a, null, new JsonObject { ["heading"] = "Åse edited" })).Expect(HttpStatusCode.OK);
        // An author has no place in the tree, and is no page to list under.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));

        // A changeset moves one page in and one out, makes one, and edits another.
        var view = await Cs.CreateAsync(host, "Restructure");
        (await host.Authoring.PostJson($"entries/{b}/move", new JsonObject { ["parent"] = a, ["changeset"] = view })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{a1}/move", new JsonObject { ["parent"] = home, ["changeset"] = view })).Expect(HttpStatusCode.OK);
        var made = Entries.LandingPage("new", "New", site: "main", parent: home);
        made["changeset"] = view;
        var created = await Entries.CreateAsync(host, made);
        (await host.Authoring.PostJson($"entries/{created}/move", new JsonObject { ["parent"] = c, ["changeset"] = view })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, d, view, new JsonObject { ["heading"] = "Dill in the view" })).Expect(HttpStatusCode.OK);

        async Task<List<string>> FindAsync(string query)
        {
            var found = new List<string>();
            string? cursor = null;
            do
            {
                var page = (await host.Authoring.GetJson($"entries?limit=2&{query}{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}")).Expect(HttpStatusCode.OK).Json;
                found.AddRange(Ids(page).Select(id => id!));
                cursor = (string?)page["next"];
                Assert.True(found.Count < 50, "the pages don't end");
            }
            while (cursor is not null);
            return found;
        }

        foreach (var layer in new[] { "", $"&changeset={view}" })
        {
            foreach (var parent in new[] { home, a, b, c })
            {
                var under = (await WalkAsync(host, $"root={parent}&depth=1{layer}")).Nodes.Where(n => n.Depth == 1).Select(n => n.Id).Order(StringComparer.Ordinal).ToList();
                foreach (var sort in new[] { "createdAt", "-createdAt", "updatedAt", "-updatedAt", "title", "-title" })
                {
                    var found = await FindAsync($"parent={parent}&sort={sort}{layer}");
                    Assert.Equal(under, found.Order(StringComparer.Ordinal));
                    // The other filters narrow it, in the same order.
                    foreach (var filter in new[] { "status=draft", "status=published", "status=changed", "locale=en", "editedBy=me", "q=d", "type=landingPage", "site=main", "site=docs" })
                    {
                        var everywhere = await FindAsync($"{filter}&sort={sort}{layer}");
                        Assert.Equal(everywhere.Where(under.Contains), await FindAsync($"parent={parent}&{filter}&sort={sort}{layer}"));
                    }
                }
            }
        }
        Assert.Equal([a, b, c, d], (await FindAsync($"parent={home}&sort=createdAt")).ToArray());
        Assert.Equal([a, a1, c, d], (await FindAsync($"parent={home}&sort=createdAt&changeset={view}")).Order(StringComparer.Ordinal).ToArray());

        // Scheduled: the changeset's pages of the section, once the page its new one goes under is live.
        (await host.Authoring.PostJson($"entries/{c}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{view}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
        Assert.Equal(new[] { b, d }.Order(StringComparer.Ordinal), (await FindAsync($"parent={home}&status=scheduled&sort=title")).Order(StringComparer.Ordinal));

        (await host.Authoring.GetJson($"entries?parent={author}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"entries?parent={Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"entries?parent={home}&deleted=true")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Entries_find_under_a_restricted_page_answers_as_the_tree_does()
    {
        const string MainOnly = "main@example.com";
        const string DocsOnly = "docs@example.com";
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{MainOnly}:Roles:0"] = "viewer",
            [$"Aronia:Access:Grants:{MainOnly}:Site"] = "main",
            [$"Aronia:Access:Grants:{DocsOnly}:Roles:0"] = "viewer",
            [$"Aronia:Access:Grants:{DocsOnly}:Site"] = "docs",
        });
        Task<string> PageAsync(string slug, string? parent, bool membersOnly = false)
        {
            var page = Entries.LandingPage(slug, slug, site: "main", parent: parent);
            if (membersOnly)
            {
                page["visibility"] = new JsonArray("members");
            }
            return Entries.CreateAndPublishAsync(host, page);
        }
        var home = await PageAsync("home", null);
        var open = await PageAsync("open", home);
        var members = await PageAsync("members", home, membersOnly: true);
        var inside = await PageAsync("inside", members);
        var stricter = await PageAsync("stricter", members, membersOnly: true);
        // A changeset restricts one more page, which has a child.
        var child = await PageAsync("child", open);
        var view = await Cs.CreateAsync(host, "Members area");
        (await host.Authoring.PostJson($"entries/{open}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = view })).Expect(HttpStatusCode.OK);

        // Who may read the published page says nothing about who may read its draft: a viewer of the site lists both.
        using var main = await ClientAsync(host, MainOnly);
        foreach (var client in new[] { host.Authoring, main })
        {
            foreach (var layer in new[] { "", $"&changeset={view}" })
            {
                foreach (var (parent, pages) in new[] { (home, new[] { open, members }), (members, [inside, stricter]), (open, [child]) })
                {
                    var tree = (await client.GetJson($"sites/main/tree?root={parent}&depth=1{layer}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Skip(1).ToDictionary(n => (string)n!["id"]!, n => n!["visibility"]?.ToJsonString());
                    var found = (await client.GetJson($"entries?parent={parent}{layer}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().ToDictionary(n => (string)n!["id"]!, n => n!["visibility"]?.ToJsonString());
                    Assert.Equal(pages.Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal));
                    Assert.Equal(tree.OrderBy(n => n.Key, StringComparer.Ordinal), found.OrderBy(n => n.Key, StringComparer.Ordinal));
                }
            }
        }

        // Someone who doesn't read the site gets the answer a page that isn't there gets, whatever the page's visibility.
        using var docs = await ClientAsync(host, DocsOnly);
        var missing = (await docs.GetJson($"entries?parent={Guid.Empty}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        foreach (var parent in new[] { home, members, inside })
        {
            var answer = (await docs.GetJson($"entries?parent={parent}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
            Assert.Equal(((string)missing["detail"]!).Replace(Guid.Empty.ToString(), parent, StringComparison.Ordinal), (string)answer["detail"]!);
            (await docs.GetJson($"sites/main/tree?root={parent}")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        }
    }

    [Fact]
    public async Task Sites_tree_walks_the_authoring_structure_depth_first_with_unpublished_pages_at_their_draft_keys()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var a1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a1", "A1", site: "main", parent: a));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: home));
        // Ids are UUIDv7: a minute apart, pages without a placement sort by when they were made.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var c = await Entries.CreateAsync(host, Entries.LandingPage("c", "C (never published)", site: "main", parent: home));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var d = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("d", "D", site: "main", parent: home));
        (await host.Authoring.PostJson($"entries/{d}/unpublish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var c1 = await Entries.CreateAsync(host, Entries.LandingPage("c1", "C1", site: "main", parent: c));

        // Depth first; c and d have no placement: c was made last, so it follows b, and d keeps its place after c when
        // unpublished (its draft key is the key it had); c's draft child is under it.
        var all = await WalkAsync(host, "limit=2");
        Assert.Equal([(home, 0, true, false), (a, 1, true, false), (a1, 2, false, false), (b, 1, false, false), (c, 1, true, false), (c1, 2, false, false), (d, 1, false, false)], all.Nodes);
        Assert.Equal(4, all.Pages);
        Assert.Equal(all.Nodes, (await WalkAsync(host, "limit=200")).Nodes);

        // Statuses and titles: c is a draft, d unpublished (a draft too), a live.
        var page = (await host.Authoring.GetJson("sites/main/tree?limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal("unpublished", (string?)page.Single(n => (string?)n!["id"] == c)!["status"]);
        Assert.Equal("unpublished", (string?)page.Single(n => (string?)n!["id"] == d)!["status"]);
        Assert.Equal("published", (string?)page.Single(n => (string?)n!["id"] == a)!["status"]);
        Assert.Equal("C (never published)", (string?)page.Single(n => (string?)n!["id"] == c)!["title"]);
        Assert.Equal(home, (string?)page.Single(n => (string?)n!["id"] == c)!["parent"]);

        // The top level only; below a page; depth from the root.
        Assert.Equal([(home, 0, true, false)], (await WalkAsync(host, "depth=0")).Nodes);
        Assert.Equal([(a, 0, true, false), (a1, 1, false, false)], (await WalkAsync(host, $"root={a}")).Nodes);
        Assert.Equal([(home, 0, true, false), (a, 1, true, false), (b, 1, false, false), (c, 1, true, false), (d, 1, false, false)],
            (await WalkAsync(host, $"root={home}&depth=1&limit=3")).Nodes);

        // A changeset's view: b moves under a (after a1), a page made there sits under c, after c1 (a page created without
        // a position goes after its siblings as the changeset leaves them, unpublished ones included: M14-A2).
        var view = await Cs.CreateAsync(host, "Restructure");
        (await host.Authoring.PostJson($"entries/{b}/move", new JsonObject { ["parent"] = a, ["changeset"] = view })).Expect(HttpStatusCode.OK);
        var made = Entries.LandingPage("new", "New", site: "main", parent: c);
        made["changeset"] = view;
        var created = await Entries.CreateAsync(host, made);
        Assert.Equal([(home, 0, true, false), (a, 1, true, false), (a1, 2, false, false), (b, 2, false, true), (c, 1, true, false), (c1, 2, false, false), (created, 2, false, true), (d, 1, false, false)],
            (await WalkAsync(host, $"changeset={view}&limit=3")).Nodes);
        // The shared drafts don't see the changeset's structure.
        Assert.Equal(all.Nodes, (await WalkAsync(host, "limit=3")).Nodes);

        // The children counted, in either view: what the walk lists, a page moved away left out and those put there counted.
        async Task<int> CountAsync(string query)
        {
            var answer = (await host.Authoring.GetJson($"sites/main/tree?limit=1&count=true&{query}")).Expect(HttpStatusCode.OK).Json["childCount"]!;
            Assert.False((bool)answer["more"]!);
            return (int)answer["count"]!;
        }
        Assert.Equal(1, await CountAsync("depth=0"));
        Assert.Equal(4, await CountAsync($"root={home}&depth=1"));
        Assert.Equal(1, await CountAsync($"root={c}"));
        Assert.Equal(0, await CountAsync($"root={b}"));
        Assert.Equal(3, await CountAsync($"root={home}&depth=1&changeset={view}"));
        Assert.Equal(2, await CountAsync($"root={a}&changeset={view}"));
        Assert.Equal(2, await CountAsync($"root={c}&changeset={view}"));
        Assert.Equal(1, await CountAsync($"depth=0&changeset={view}"));
        Assert.Null((await host.Authoring.GetJson("sites/main/tree?limit=1")).Expect(HttpStatusCode.OK).Json["childCount"]);

        // A cursor belongs to its walk.
        var first = (await host.Authoring.GetJson("sites/main/tree?limit=1")).Expect(HttpStatusCode.OK).Json;
        (await host.Authoring.GetJson($"sites/main/tree?limit=1&depth=1&cursor={first["next"]}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson("sites/main/tree?cursor=bm9wZQ")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson("sites/nowhere/tree")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await host.Authoring.GetJson($"sites/docs/tree?root={a}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    /// <summary>
    /// A count stops at 5 000 and says there are more, and reads no more than that of the indexes whatever else there is.
    /// SQLite's steps are counted in <c>ManyPagesTests</c> (Aronia.Sqlite.Tests).
    /// </summary>
    [Fact]
    public async Task Sites_tree_counts_a_long_sections_children_to_a_bound()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own blocks; SQLite's counterpart is in ManyPagesTests.");
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await LatencyBenchmark.SeedAsync(host, Guid.Parse(home), 12_000, 2, Ct);
        await LatencyBenchmark.ExecuteAsync(host, "ANALYZE aronia.placements", Ct);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        Guid section;
        await using (var find = new NpgsqlCommand("SET search_path = aronia; SELECT parent_id FROM placements WHERE parent_id IS NOT NULL GROUP BY parent_id ORDER BY count(*) DESC LIMIT 1", connection))
        {
            section = (Guid)(await find.ExecuteScalarAsync(Ct))!;
        }
        var counted = (await host.Authoring.GetJson($"sites/main/tree?root={section}&depth=1&limit=1&count=true")).Expect(HttpStatusCode.OK).Json["childCount"]!;
        Assert.Equal(5000, (int)counted["count"]!);
        Assert.True((bool)counted["more"]!);

        // Through the index, never the table from its start; what a changeset moves is looked at in the rows, still bounded.
        foreach (var (excluding, bound) in new[] { (false, 1000L), (true, 6000L) })
        {
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + PostgresContentStore.TreeChildCountSql(top: false, excluding), connection);
            explain.Parameters.Add(new NpgsqlParameter { Value = "main" });
            explain.Parameters.Add(new NpgsqlParameter { Value = section });
            explain.Parameters.Add(new NpgsqlParameter { Value = new[] { Guid.Parse(home) } });
            explain.Parameters.Add(new NpgsqlParameter { Value = 5001 });
            var plan = (string)(await explain.ExecuteScalarAsync(Ct))!;
            var root = JsonNode.Parse(plan)![0]!["Plan"]!;
            var blocks = (long)root["Shared Hit Blocks"]! + (long)root["Shared Read Blocks"]!;
            TestContext.Current.TestOutputHelper?.WriteLine($"excluding {excluding}: {blocks} blocks");
            Assert.DoesNotContain("Seq Scan", plan, StringComparison.Ordinal);
            Assert.True(blocks <= bound, $"{blocks} blocks: {plan}");
        }
    }

    // entries.search

    private static async Task IndexAsync(AroniaTestHost host) =>
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(Ct);

    private static async Task<List<(string Id, bool Drafted, string Locale)>> SearchAsync(HttpClient client, string query)
    {
        var hits = new List<(string, bool, string)>();
        string? cursor = null;
        do
        {
            var page = (await client.GetJson($"entries/search?{query}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            hits.AddRange(page["items"]!.AsArray().Select(h => ((string)h!["entry"]!["id"]!, (bool)h["drafted"]!, (string)h["matchedLocale"]!)));
            cursor = (string?)page["next"];
        }
        while (cursor is not null && hits.Count < 2_000);
        return hits;
    }

    private static string Q(string text) => "q=" + Uri.EscapeDataString(text);

    private static JsonObject TextBody(string text) => new() { ["body"] = new JsonObject { ["$markdown"] = text } };

    private static async Task<List<(string Id, bool Drafted, string Locale, bool InTitle, string Snippet, int Matches)>> SearchHitsAsync(HttpClient client, string query)
    {
        var hits = new List<(string Id, bool Drafted, string Locale, bool InTitle, string Snippet, int Matches)>();
        string? cursor = null;
        do
        {
            var page = (await client.GetJson($"entries/search?{query}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            foreach (var h in page["items"]!.AsArray())
            {
                var snippet = h!["snippet"]!;
                hits.Add(((string)h["entry"]!["id"]!, (bool)h["drafted"]!, (string)h["matchedLocale"]!, (bool)h["inTitle"]!,
                    (string?)snippet["text"] ?? "", snippet["matches"]!.AsArray().Count));
            }
            cursor = (string?)page["next"];
        }
        while (cursor is not null && hits.Count < 2_000);
        return hits;
    }

    [Fact]
    public async Task Entries_search_finds_a_stop_word_in_published_drafted_and_changeset_titles()
    {
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "main", parent: root, extra: TextBody("Opening words about gardens and more.")));
        var halvard = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("halvard", "About Halvard", site: "main", parent: root));
        var sea = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("sea", "What we know about the sea", site: "main", parent: root));
        var onlyText = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("garden", "Garden", site: "main", parent: root, extra: TextBody("All about flowers.")));
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "About the draft", site: "main", parent: root));
        var view = await Cs.CreateAsync(host, "Spring");
        var made = Entries.LandingPage("made", "About in a changeset", site: "main", parent: root);
        made["changeset"] = view;
        var inView = await Entries.CreateAsync(host, made);
        await IndexAsync(host);

        var hits = await SearchHitsAsync(host.Authoring, Q("about") + "&locale=en");
        // Titles only, shortest first: "About", "About Halvard" (2 words), "About the draft" (3 words), "What we know about the sea" (6).
        Assert.Equal([about, halvard, draft, sea], hits.Select(h => h.Id));
        Assert.All(hits, h => Assert.True(h.InTitle));
        Assert.Equal([false, false, true, false], hits.Select(h => h.Drafted));
        Assert.DoesNotContain(onlyText, hits.Select(h => h.Id));
        // The snippet is the opening text with nothing marked.
        Assert.All(hits, h => Assert.Equal(0, h.Matches));
        Assert.Contains("Opening words", hits[0].Snippet, StringComparison.Ordinal);
        // Paging a page at a time gives the same list.
        Assert.Equal(hits.Select(h => h.Id), (await SearchHitsAsync(host.Authoring, Q("about") + "&locale=en&limit=1")).Select(h => h.Id));

        // A changeset's view finds its own draft by its title too, as it finds the published ones.
        var viewed = await SearchHitsAsync(host.Authoring, Q("about") + $"&locale=en&changeset={view}");
        var hit = viewed.Single(h => h.Id == inView);
        Assert.True(hit.InTitle);
        Assert.True(hit.Drafted);
        Assert.Contains(about, viewed.Select(h => h.Id));
        Assert.Contains(halvard, viewed.Select(h => h.Id));
    }

    [Fact]
    public async Task Entries_search_reads_phrases_or_and_exclusions_of_stop_words()
    {
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var who = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("who", "Who we are", site: "main", parent: root));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("sea", "About the sea", site: "main", parent: root));
        var garden = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("garden", "The garden", site: "main", parent: root, extra: TextBody("All about flowers.")));
        var contact = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("contact", "Contact us", site: "main", parent: root));
        var halvard = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("halvard", "About Halvard", site: "main", parent: root));
        await IndexAsync(host);

        foreach (var q in new[] { "who we are", "\"who we are\"" })
        {
            var hits = await SearchHitsAsync(host.Authoring, Q(q) + "&locale=en");
            Assert.Equal([who], hits.Select(h => h.Id));
            Assert.True(hits[0].InTitle);
        }
        // Only exclusions, or a stop word beside one, find nothing.
        foreach (var q in new[] { "-about", "the or -about", "!!!" })
        {
            Assert.Empty(await SearchHitsAsync(host.Authoring, Q(q) + "&locale=en"));
        }
        // Beside a stop word, an exclusion applies to the title only: this page's body still says "about".
        var found = await SearchHitsAsync(host.Authoring, Q("the -about") + "&locale=en");
        Assert.Equal([garden], found.Select(h => h.Id));
        Assert.True(found[0].InTitle);
        // Mixed queries keep their usual behaviour.
        Assert.Equal([contact], (await SearchHitsAsync(host.Authoring, Q("contact us") + "&locale=en")).Select(h => h.Id));
        Assert.Equal([halvard], (await SearchHitsAsync(host.Authoring, Q("about halvard") + "&locale=en")).Select(h => h.Id));
    }

    [Fact]
    public async Task Entries_search_reads_stop_words_in_each_locale()
    {
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "main", parent: root));
        var halvard = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("halvard", "About Halvard", site: "main", parent: root));
        var (author, _) = await Entries.DocsRootAsync(host);
        var nbRoot = await Entries.CreateAndPublishAsync(host, Entries.Article("hjem", "Hjem", author, locale: "nb"));
        var norsk = await Entries.CreateAndPublishAsync(host, Entries.Article("havn", "Havn", author, parent: nbRoot, locale: "nb", extra: TextBody("Vi skriver about her.")));
        var omOss = await Entries.CreateAndPublishAsync(host, Entries.Article("om-oss", "Om oss", author, parent: nbRoot, locale: "nb"));
        await IndexAsync(host);

        // Without a locale: English titles first, then the Norwegian text match; each entry once.
        var all = await SearchHitsAsync(host.Authoring, Q("about"));
        Assert.Equal([about, halvard, norsk], all.Select(h => h.Id));
        Assert.Equal([true, true, false], all.Select(h => h.InTitle));
        Assert.Equal(["en", "en", "nb"], all.Select(h => h.Locale));
        Assert.Equal(all.Count, all.Select(h => h.Id).Distinct().Count());

        // Norwegian's stop words are found in a Norwegian title; SQLite has no stop words but English's, and finds it too.
        var norwegian = await SearchHitsAsync(host.Authoring, Q("om oss") + "&locale=nb");
        Assert.Equal([omOss], norwegian.Select(h => h.Id));
        Assert.True(norwegian[0].InTitle);
    }

    [Fact]
    public async Task Entries_search_filters_a_stop_word_by_type_and_site()
    {
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var main = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about-main", "About main", site: "main", parent: root));
        var person = await Entries.CreateAndPublishAsync(host, Entries.Author("About the author"));
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        var docs = await Entries.CreateAndPublishAsync(host, Entries.Article("about-docs", "About docs", author, parent: docsRoot));
        await IndexAsync(host);

        Assert.Equal([main], (await SearchHitsAsync(host.Authoring, Q("about") + "&type=landingPage")).Select(h => h.Id));
        Assert.Equal([person], (await SearchHitsAsync(host.Authoring, Q("about") + "&type=author")).Select(h => h.Id));
        Assert.Equal([docs], (await SearchHitsAsync(host.Authoring, Q("about") + "&site=docs&type=article")).Select(h => h.Id));
        var inDocs = await SearchHitsAsync(host.Authoring, Q("about") + "&site=docs");
        Assert.Contains(docs, inDocs.Select(h => h.Id));
        Assert.DoesNotContain(main, inDocs.Select(h => h.Id));
    }

    [Fact]
    public async Task Entries_search_finds_drafts_unpublished_entries_and_a_changesets_view_and_pages_by_rank()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var live = await Entries.CreateAndPublishAsync(host, Entries.Article("live", "Harbour lights", author, parent: root));
        var drafted = await Entries.CreateAndPublishAsync(host, Entries.Article("drafted", "Quiet morning", author, parent: root));
        (await Cs.PatchAsync(host, drafted, null, new JsonObject { ["heading"] = "Harbour at dawn" }, "en")).Expect(HttpStatusCode.OK);
        var unpublished = await Entries.CreateAsync(host, Entries.Article("new", "A harbour guide", author, parent: root));
        var deleted = await Entries.CreateAndPublishAsync(host, Entries.Article("gone", "Harbour history", author, parent: root));
        (await host.Authoring.PostJson($"entries/{deleted}/delete")).Expect(HttpStatusCode.OK);
        var norsk = await Entries.CreateAsync(host, Entries.Article("havn", "Havnen om natten", author, parent: root, locale: "nb"));
        var view = await Cs.CreateAsync(host, "Rename");
        (await Cs.PatchAsync(host, live, view, new JsonObject { ["heading"] = "City lights" }, "en")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);

        // The shared drafts: the drafted heading (not the published one), the unpublished entry, the live one; not the deleted.
        var shared = await SearchAsync(host.Authoring, "q=harbour&locale=en");
        Assert.Equal(new[] { live, drafted, unpublished }.Order(), shared.Select(h => h.Id).Order());
        Assert.True(shared.Single(h => h.Id == drafted).Drafted);
        Assert.False(shared.Single(h => h.Id == live).Drafted);
        Assert.Empty(await SearchAsync(host.Authoring, "q=quiet+morning&locale=en"));
        // A page at a time, the same matches.
        Assert.Equal(shared.Select(h => h.Id), (await SearchAsync(host.Authoring, "q=harbour&locale=en&limit=1")).Select(h => h.Id));

        // The changeset's view: its rename hides the live heading; the rest is the shared drafts'... as published.
        var inView = await SearchAsync(host.Authoring, $"q=harbour&locale=en&changeset={view}");
        Assert.DoesNotContain(live, inView.Select(h => h.Id));
        Assert.Contains(live, (await SearchAsync(host.Authoring, $"q=city&changeset={view}")).Select(h => h.Id));
        Assert.Empty(await SearchAsync(host.Authoring, "q=city"));

        // Locales, types, snippets.
        Assert.Equal([(norsk, true, "nb")], await SearchAsync(host.Authoring, "q=havnen"));
        Assert.Empty(await SearchAsync(host.Authoring, "q=harbour&type=author"));
        var hit = (await host.Authoring.GetJson("entries/search?q=dawn")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal("Harbour at dawn", (string?)hit["entry"]!["title"]);
        var snippet = hit["snippet"]!;
        var match = snippet["matches"]![0]!;
        Assert.Equal("dawn", ((string)snippet["text"]!)[(int)match["start"]!..(int)match["end"]!]);

        // A viewer reads it too (content:read); the input is checked.
        using var viewer = await ClientAsync(host, Viewer, "content:read");
        Assert.NotEmpty(await SearchAsync(viewer, "q=harbour"));
        (await host.Authoring.GetJson("entries/search?q=")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries/search?q=x&cursor=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }

    [Fact]
    public async Task Entries_search_puts_a_title_with_the_words_before_a_text_with_them()
    {
        await using var host = await StartAsync();
        static JsonObject Text(string text) => new()
        {
            ["body"] = JsonNode.Parse($$"""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"{{text}}"}]}]}"""),
        };
        var many = string.Concat(Enumerable.Repeat("rain jacket ", 60));
        var (author, root) = await Entries.DocsRootAsync(host);
        var published = await Entries.CreateAndPublishAsync(host, Entries.Article("care", "Look after your rain jacket", author, parent: root));
        var draft = await Entries.CreateAsync(host, Entries.Article("new", "A new rain jacket", author, parent: root));
        var person = await Entries.CreateAndPublishAsync(host, Entries.Author("Jacket Rain"));
        var workshop = await Entries.CreateAndPublishAsync(host, Entries.Article("workshop", "Our workshop", author, parent: root, extra: Text(many)));
        // One of the words in the title, both in the text.
        var layers = await Entries.CreateAsync(host, Entries.Article("layers", "What to wear in rain", author, parent: root, extra: Text(many)));
        var summary = await Entries.CreateAndPublishAsync(host, Entries.Article("summary", "Autumn", author, parent: root, extra: new JsonObject { ["summary"] = many[..240] }));
        var one = await Entries.CreateAsync(host, Entries.Article("one", "Rain", author, parent: root));
        var view = await Cs.CreateAsync(host, "Spring");
        await IndexAsync(host);

        async Task CheckAsync(string query)
        {
            var items = (await host.Authoring.GetJson($"entries/search?{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var found = items.Select(i => ((string)i!["entry"]!["id"]!, (bool)i["inTitle"]!)).ToList();
            Assert.Equal(new[] { published, draft, person }.Order(), found.Take(3).Select(f => f.Item1).Order());
            Assert.Equal(new[] { workshop, layers, summary }.Order(), found.Skip(3).Select(f => f.Item1).Order());
            Assert.Equal([true, true, true, false, false, false], found.Select(f => f.Item2));
            // The texts say it so often that they rank higher: the title alone puts the others first.
            Assert.True((float)items[3]!["rank"]! > (float)items[0]!["rank"]!);
            Assert.Equal(found.Select(f => f.Item1), (await SearchAsync(host.Authoring, query + "&limit=1")).Select(h => h.Id));
            Assert.Equal(found.Select(f => f.Item1), (await SearchAsync(host.Authoring, query + "&limit=2")).Select(h => h.Id));
        }
        await CheckAsync("q=rain+jacket&locale=en");
        await CheckAsync("q=rain+jacket");
        await CheckAsync($"q=rain+jacket&changeset={view}");
        // A page with one of the words isn't among them; asked for by either, it is.
        Assert.Contains(one, (await SearchAsync(host.Authoring, "q=rain+or+jacket")).Select(h => h.Id));

        // A field with the title's weight is still text.
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        var rules = Aronia.Query.SearchRules.Of("article", new Aronia.Query.SearchField("summary", "A", false), new Aronia.Query.SearchField("body", "A", true));
        await storage.Query.IndexSearchDocumentsAsync(null, rules, DateTimeOffset.UtcNow, Ct);
        await CheckAsync("q=rain+jacket&locale=en");
    }

    /// <summary>A host from before titles were kept may index first after the upgrade, and record the configurations as built.</summary>
    [Theory]
    [InlineData("search_documents")]
    [InlineData("draft_search_documents")]
    public async Task Search_documents_without_a_title_are_built_again(string table)
    {
        await using var host = await StartAsync();
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("Rain Jacket"));
        var draft = await Entries.CreateAsync(host, Entries.Author("Jacket Rain"));
        await IndexAsync(host);
        async Task<List<(string, bool)>> FindAsync() => [.. (await host.Authoring.GetJson("entries/search?q=rain+jacket")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Select(i => ((string)i!["entry"]!["id"]!, (bool)i["inTitle"]!)).Order()];
        var all = new[] { (published, true), (draft, true) }.Order();
        Assert.Equal(all, await FindAsync());

        await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET title = NULL");
        Assert.Contains(await FindAsync(), f => !f.Item2);
        await IndexAsync(host);
        Assert.Equal(all, await FindAsync());
        Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE title IS NULL"));
    }

    /// <summary>A host from before titles' words were kept may index first after the upgrade, and record the configurations as built.</summary>
    [Theory]
    [InlineData("search_documents")]
    [InlineData("draft_search_documents")]
    public async Task Search_documents_without_title_words_are_built_again(string table)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "title_words is a Postgres column; SQLite's title index holds stop words already.");
        await using var host = await StartAsync();
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("About Rain"));
        var draft = await Entries.CreateAsync(host, Entries.Author("Rain About"));
        await IndexAsync(host);
        async Task<List<(string, bool)>> FindAsync() => [.. (await host.Authoring.GetJson("entries/search?q=about")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Select(i => ((string)i!["entry"]!["id"]!, (bool)i["inTitle"]!)).Order()];
        var all = new[] { (published, true), (draft, true) }.Order();
        Assert.Equal(all, await FindAsync());

        var missing = table == "search_documents" ? published : draft;
        await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET title_words = NULL");
        Assert.DoesNotContain(await FindAsync(), f => f.Item1 == missing);
        await IndexAsync(host);
        Assert.Equal(all, await FindAsync());
        Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE title_words IS NULL"));
    }

    /// <summary>A search reads the newest 1 000 matches of a language: an entry whose title matches is found whatever its age.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entries_search_finds_an_old_title_among_more_newer_texts_than_it_reads(bool published)
    {
        await using var host = await StartAsync();
        Task<string> MakeAsync(string name, string bio) =>
            published ? Entries.CreateAndPublishAsync(host, Entries.Author(name, bio)) : Entries.CreateAsync(host, Entries.Author(name, bio));
        var oldest = await MakeAsync("Rain jacket", "Autumn");
        // Its title has the words, and its text one that is asked not to be there.
        var without = await MakeAsync("Jacket for rain", "With a hood");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await Parallel.ForEachAsync(Enumerable.Range(0, 1_010), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
            async (i, _) => await MakeAsync($"Author {i}", "a rain jacket"));
        var rules = Aronia.Query.SearchRules.Of("author", new Aronia.Query.SearchField("name", "A", false), new Aronia.Query.SearchField("bio", "C", false));
        await host.Services.GetRequiredService<Aronia.Storage.IStorage>().Query.IndexSearchDocumentsAsync(null, rules, DateTimeOffset.UtcNow, Ct);

        foreach (var query in new[] { "q=rain+jacket&locale=en", "q=rain+jacket" })
        {
            var items = (await host.Authoring.GetJson($"entries/search?{query}&limit=3")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal([(oldest, true), (without, true)], items.Take(2).Select(i => ((string)i!["entry"]!["id"]!, (bool)i["inTitle"]!)).OrderBy(i => i.Item1 == without));
            Assert.False((bool)items[2]!["inTitle"]!);
        }
        // Every match read is on one page, once, and the pages have the titles first.
        var all = (await SearchAsync(host.Authoring, "q=rain+jacket&limit=50")).Select(h => h.Id).ToList();
        Assert.Equal(1_002, all.Count);
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(new[] { oldest, without }.Order(), all.Take(2).Order());
        Assert.Equal(oldest, (await SearchAsync(host.Authoring, "q=rain+jacket+-hood&limit=50"))[0].Id);
        Assert.DoesNotContain(without, (await SearchAsync(host.Authoring, "q=rain+jacket+-hood&limit=50")).Select(h => h.Id));
    }
}
