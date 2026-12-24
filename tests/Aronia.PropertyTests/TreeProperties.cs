using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;
using Aronia.TestStorage;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// The paged tree against a reference walk (docs/spec/06-api.md#trees): random trees (bushy, deep, wide, sort-key ties),
/// pages live in one locale, both or neither, visibilities a reader may or may not see, and random roots, depths, page
/// sizes and work budgets. Paging through the walk must give the reference's pages in depth-first pre-order (siblings by
/// sort key, then id) with the same depth, parent and hasChildren, published and through a preview stack; and a preview
/// stack with changes (pages created, moved, renamed, taken down, the mount of the stories pointed elsewhere) must walk as publishing it does, with the same addresses.
/// </summary>
public sealed class TreeProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(5, n / 2) : 15;

    private static string? Seed => Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Visibilities = ["public", "signedIn", "members", "staff"];

    // ---------------------------------------------------------------------------------------------------------------
    // The reference
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A row of a locale's tree: what the walk reads.</summary>
    private sealed record Row(Guid Id, Guid? Parent, string Key, string Visibility);

    /// <summary>What an item of the walk says: the page, its depth, its parent and whether it has children the reader sees.</summary>
    private sealed record Item(Guid Id, int Depth, Guid? Parent, bool HasChildren)
    {
        public override string ToString() => $"{Id}@{Depth}<{Parent?.ToString() ?? "-"}{(HasChildren ? "+" : "")}";
    }

    /// <summary>
    /// The walk by definition: from the root (the first top-level page the reader sees, by sort key then id, when none is
    /// given), each page and then its children the reader sees, in that order, down to the depth limit. Ids order as
    /// Postgres orders uuids (by their bytes, which is their text's ordinal order).
    /// </summary>
    private static List<Item> Reference(IReadOnlyCollection<Row> rows, Guid? root, int depth, IReadOnlySet<string>? sees)
    {
        bool Sees(Row r) => sees is null || sees.Contains(r.Visibility);
        var byId = rows.ToDictionary(r => r.Id);
        var children = rows.Where(r => r.Parent is not null).ToLookup(r => r.Parent!.Value);
        IEnumerable<Row> Ordered(IEnumerable<Row> siblings) =>
            siblings.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Id.ToString(), StringComparer.Ordinal);
        var start = root is { } id
            ? byId.GetValueOrDefault(id)
            : Ordered(rows.Where(r => r.Parent is null && Sees(r))).FirstOrDefault();
        var result = new List<Item>();
        if (start is null || !Sees(start))
        {
            return result;
        }
        void Visit(Row row, int level)
        {
            var kids = Ordered(children[row.Id].Where(Sees)).ToList();
            result.Add(new Item(row.Id, level, row.Parent, kids.Count > 0));
            if (level < depth)
            {
                foreach (var kid in kids)
                {
                    Visit(kid, level + 1);
                }
            }
        }
        Visit(start, 0);
        return result;
    }

    private static async Task<List<Row>> RowsAsync(AroniaTestHost host, string site, string locale)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            "SELECT entry_id, parent_id, sort_key, visibility FROM aronia.published_documents WHERE site_id = $1 AND locale = $2 AND sort_key IS NOT NULL");
        command.Bind(site);
        command.Bind(locale);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new Row(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
        }
        return rows;
    }

    /// <summary>
    /// Pages through a walk (<paramref name="page"/> answers a cursor with a page, null for a 404 at the start) and checks
    /// each page's size; a page may hold fewer items than the limit (none, when the budget ran out), but the walk ends.
    /// </summary>
    private static async Task<List<Item>?> WalkAsync(Func<string?, Task<JsonObject?>> page, int limit, int bound)
    {
        var items = new List<Item>();
        string? cursor = null;
        for (var pages = 0; ; pages++)
        {
            if (pages > bound)
            {
                throw new PropertyFailure($"The walk took more than {bound} pages ({items.Count} items so far).");
            }
            var json = await page(cursor);
            if (json is null)
            {
                if (cursor is not null)
                {
                    throw new PropertyFailure("A page after the first was a 404.");
                }
                return null;
            }
            var got = json["items"]!.AsArray();
            if (got.Count > limit)
            {
                throw new PropertyFailure($"A page held {got.Count} items, over its limit of {limit}.");
            }
            items.AddRange(got.Select(i => new Item(Guid.Parse((string)i!["id"]!), (int)i["depth"]!,
                i["sys"]!["parent"] is { } parent ? Guid.Parse((string)parent!) : null, (bool)i["hasChildren"]!)));
            cursor = (string?)json["next"];
            if (cursor is null)
            {
                return items;
            }
        }
    }

    private static void Compare(List<Item> expected, List<Item>? actual, string what)
    {
        if (actual is null)
        {
            if (expected.Count != 0)
            {
                throw new PropertyFailure($"{what}: a 404, but the reference has {expected.Count} items.");
            }
            return;
        }
        if (expected.Count == 0)
        {
            throw new PropertyFailure($"{what}: {actual.Count} items, but the reference is a 404.");
        }
        for (var i = 0; i < Math.Max(expected.Count, actual.Count); i++)
        {
            var e = i < expected.Count ? expected[i] : null;
            var a = i < actual.Count ? actual[i] : null;
            if (e != a)
            {
                throw new PropertyFailure($"{what}: item {i} is {a?.ToString() ?? "missing"}, the reference's {e?.ToString() ?? "missing"} " +
                    $"({actual.Count} items, the reference {expected.Count}).");
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Random trees, written straight into the read model
    // ---------------------------------------------------------------------------------------------------------------

    private enum Shape { Bushy, Deep, Wide, Mixed }

    /// <summary>A page of a generated tree: its parent (an earlier page, -1 for the root), sort key, liveness per locale and visibility.</summary>
    private sealed record Page(int Parent, string Key, bool En, bool Nb, string Visibility);

    private sealed record TreeCase(Page[] Pages, bool RootLive, string RootVisibility, int Depth, int Limit, int Budget, bool DefaultRoot, int Reader, bool Nb)
    {
        public override string ToString() =>
            $"{Pages.Length} pages, root {(RootLive ? "live" : "not live")} {RootVisibility}, depth {Depth}, limit {Limit}, budget {Budget}, " +
            $"{(DefaultRoot ? "default root, " : "")}reader {Reader}, {(Nb ? "nb" : "en")}: " +
            string.Join(" ", Pages.Select((p, i) => $"{i}<{p.Parent}:{p.Key}{(p.En ? "e" : "")}{(p.Nb ? "n" : "")}{p.Visibility[0]}"));
    }

    private static readonly Gen<string> KeyChar = Gen.Char["0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"].Select(c => c.ToString());

    /// <summary>Sort keys: from a few values (ties among siblings, broken by id) or longer ones (rarely equal).</summary>
    private static readonly Gen<string> TiedKey = Gen.OneOfConst("a", "b", "c");

    private static readonly Gen<string> SpreadKey = Gen.String[Gen.Char["0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"], 1, 4];

    private static Gen<Page[]> PagesGen(Shape shape, bool ties) =>
        Gen.Int[1, 300].SelectMany(count => Gen.Select(Gen.Int[0, 1_000_000].Array[count], (ties ? TiedKey : SpreadKey).Array[count],
            Gen.Int[0, 9].Array[count], Gen.Int[0, 9].Array[count], Gen.Int[0, 9].Array[count], Gen.Int[0, 15], Gen.Int[0, 3],
            (picks, keys, en, nb, vis, liveness, hiding) => Levelled(Enumerable.Range(0, count).Select(i => new Page(
                shape switch
                {
                    Shape.Deep => i == 0 ? -1 : picks[i] % 5 == 0 ? picks[i] % i - 1 : i - 1,
                    Shape.Wide => i == 0 || picks[i] % 10 != 0 ? -1 : picks[i] % i,
                    Shape.Bushy => picks[i] % (i + 1) - 1,
                    _ => i == 0 ? -1 : (picks[i] % 3) switch { 0 => i - 1, 1 => -1, _ => picks[i] % i },
                },
                keys[i],
                // Liveness: from most pages live to most pages not (per locale), and visibility from all public to mostly hidden.
                en[i] >= liveness % 8, nb[i] >= liveness / 2,
                vis[i] < 7 - 2 * hiding ? "public" : Visibilities[1 + vis[i] % 3])).ToArray())));

    /// <summary>
    /// The pages with any page deeper than <see cref="MaxLevel"/> moved under the root: a placement's tree path (an id per
    /// level) has to fit its index, which holds about 70 levels.
    /// </summary>
    private static Page[] Levelled(Page[] pages)
    {
        var levels = new int[pages.Length];
        for (var i = 0; i < pages.Length; i++)
        {
            if (pages[i].Parent >= 0 && levels[pages[i].Parent] + 1 > MaxLevel)
            {
                pages[i] = pages[i] with { Parent = -1 };
            }
            levels[i] = pages[i].Parent < 0 ? 1 : levels[pages[i].Parent] + 1;
        }
        return pages;
    }

    private const int MaxLevel = 66;

    private static readonly Gen<TreeCase> TreeCaseGen =
        Gen.Select(Gen.Enum<Shape>(), Gen.Bool, Gen.Int[0, 9], Gen.Int[0, 3])
            .SelectMany(t => Gen.Select(PagesGen(t.Item1, t.Item2),
                Gen.Frequency((1, Gen.Const(false)), (12, Gen.Const(true))), Gen.Int[0, 9],
                Gen.Frequency((3, Gen.Int[0, 3]), (2, Gen.Int[4, 12]), (2, Gen.Const(64))),
                Gen.Frequency((3, Gen.Int[1, 4]), (3, Gen.Int[5, 20]), (1, Gen.Int[21, 500])),
                Gen.Frequency((3, Gen.Int[1, 5]), (3, Gen.Int[6, 40]), (1, Gen.Const(QueryOptions.DefaultTreeBudget))),
                Gen.Int[0, 9], Gen.Int[0, 2].Select(Gen.Bool, (r, nb) => (r, nb)),
                (pages, rootLive, rootVis, depth, limit, budget, defaultRoot, reader) => new TreeCase(pages, rootLive, rootVis < 8 ? "public" : "members",
                    depth, limit, budget, defaultRoot == 0, reader.r, reader.nb)));

    /// <summary>Writes a generated tree under a new top-level page of the docs site (en and nb): entries, placements and the documents of the locales its pages are live in.</summary>
    private static async Task<(Guid Root, Guid[] Ids)> SeedAsync(AroniaTestHost host, TreeCase tree)
    {
        var root = Guid.NewGuid();
        var ids = tree.Pages.Select(_ => Guid.NewGuid()).ToArray();
        var all = new List<(Guid Id, Guid? Parent, string Key, string Path, bool En, bool Nb, string Visibility)>
        {
            // The root sorts first among the top-level pages ("0"), so a default root finds it.
            (root, null, "0", root.ToString(), tree.RootLive, tree.RootLive, tree.RootVisibility),
        };
        var paths = new string[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var page = tree.Pages[i];
            var parent = page.Parent < 0 ? root : ids[page.Parent];
            paths[i] = (page.Parent < 0 ? root.ToString() : paths[page.Parent]) + "/" + ids[i];
            all.Add((ids[i], parent, page.Key, paths[i], page.En, page.Nb, page.Visibility));
        }
        var documents = all.SelectMany(p => new[] { ("en", p.En), ("nb", p.Nb) }.Where(l => l.Item2).Select(l => (p.Id, p.Parent, p.Key, p.Visibility, Locale: l.Item1))).ToList();
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var transaction = await connection.BeginAsync();
        // Earlier cases' roots sort after this one's, so the default root is the newest case's when the reader sees it.
        await connection.ExecuteAsync("UPDATE aronia.placements SET sort_key = 'z' || sort_key WHERE site_id = 'docs' AND parent_id IS NULL");
        await connection.ExecuteAsync("UPDATE aronia.published_documents SET sort_key = 'z' || sort_key WHERE site_id = 'docs' AND parent_id IS NULL AND sort_key IS NOT NULL");
        // The rows travel as one JSON array, which both databases take apart.
        var pages = new JsonArray([.. all.Select((p, n) => (JsonNode)new JsonObject { ["id"] = p.Id.ToString(), ["parent"] = p.Parent?.ToString(), ["key"] = p.Key, ["path"] = p.Path, ["n"] = n })]).ToJsonString();
        var rows = new JsonArray([.. documents.Select(d => (JsonNode)new JsonObject { ["id"] = d.Id.ToString(), ["parent"] = d.Parent?.ToString(), ["key"] = d.Key, ["vis"] = d.Visibility, ["locale"] = d.Locale })]).ToJsonString();
        var each = connection.IsSqlite ? "SELECT value AS p FROM json_each($1)" : "SELECT value AS p FROM jsonb_array_elements($1::jsonb)";
        await connection.ExecuteAsync($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT (p ->> 'id')::uuid, 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}', 1 FROM ({{each}}) x
            """, pages);
        // Siblings never share a placement's key (placements_sibling_key), so the placements get distinct ones in the same
        // order; the documents keep the generated keys, ties included, so the walk's tiebreak by id stays exercised.
        await connection.ExecuteAsync($"""
            INSERT INTO aronia.placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT (p ->> 'id')::uuid, (p ->> 'parent')::uuid, (p ->> 'key') || 'z' || (p ->> 'n'), 'docs', p ->> 'path' FROM ({each}) x
            """, pages);
        await connection.ExecuteAsync($"""
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                SELECT 'docs', (p ->> 'id')::uuid, p ->> 'locale', 'article', p ->> 'vis',
                       jsonb_build_object('id', p ->> 'id', 'type', 'article', 'locale', p ->> 'locale',
                           'sys', jsonb_build_object('site', 'docs', 'version', p ->> 'id', 'status', 'published', 'title', 'Page', 'url', '/' || (p ->> 'locale') || '/' || (p ->> 'id'),
                               'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                               'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', p ->> 'parent', 'requestedLocale', p ->> 'locale'),
                           'fields', jsonb_build_object('slug', 'p' || (p ->> 'id'), 'heading', 'Page')),
                       'seed', now(), 'seed', (p ->> 'parent')::uuid, p ->> 'key'
                FROM ({each}) x
            """, rows);
        // Bulk seeds write the find keys of what they made, as the store does at commit (no parts here, so none).
        await connection.ExecuteAsync(connection.Of("SELECT aronia.refresh_entry_find_keys($1, '{}')", "SELECT $1"), (object)all.Select(p => p.Id).ToArray());
        await transaction.CommitAsync(Ct);
        return (root, ids);
    }

    private static readonly Reader[] Readers =
    [
        Reader.Anonymous,
        Reader.WithGroups(["members"]),
        Reader.Preview,
    ];

    [Fact]
    public async Task Paging_through_the_tree_walks_it_as_the_reference_does()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var options = host.Services.GetRequiredService<QueryOptions>();
        var site = host.Services.GetRequiredService<SchemaRegistry>().FindServedSite("docs")!;
        var api = new Api(host);
        // A preview stack of the shared drafts (none in the docs site): the stack's statement over the published rows.
        var token = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = "docs", ["shared"] = true }, HttpStatusCode.Created))["secret"]!;
        var walks = 0;
        try
        {
            await TreeCaseGen.SampleAsync(async tree =>
            {
                var (root, _) = await SeedAsync(host, tree);
                options.TreeBudget = tree.Budget;
                var locale = tree.Nb ? "nb" : "en";
                var rows = await RowsAsync(host, "docs", locale);
                Guid? start = tree.DefaultRoot ? null : root;
                var bound = 10 + 4 * (rows.Count + 1);

                // Published, as each reader sees it.
                var reader = Readers[tree.Reader];
                var expected = Reference(rows, start, tree.Depth, reader.SeesEverything ? null : reader.Visibility);
                var scope = new ReadScope(ReadSource.Published, site, reader);
                var published = await WalkAsync(async cursor =>
                {
                    var result = await engine.TreeAsync(scope with { Cache = new QueryCache() }, new TreeRequest
                    {
                        Root = start, Depth = tree.Depth, Locale = locale, Select = "slug", Limit = tree.Limit, Cursor = cursor,
                    }, Ct);
                    walks++;
                    return result.Problem is { Status: 404 } ? null : result.Body ?? throw new PropertyFailure($"The tree failed: {result.Problem?.Detail}");
                }, tree.Limit, bound);
                Compare(expected, published, $"published ({reader.Visibility.Count} visibilities{(reader.SeesEverything ? ", all" : "")})");

                // The preview stack sees every visibility.
                var everything = Reference(rows, start, tree.Depth, null);
                var preview = await WalkAsync(async cursor =>
                {
                    var (status, json) = await api.QueryStatusAsync(
                        $"sites/docs/tree?locale={locale}&depth={tree.Depth}&limit={tree.Limit}&select=slug" + (start is null ? "" : $"&root={start}") +
                        (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), token);
                    walks++;
                    return status == HttpStatusCode.NotFound ? null : json;
                }, tree.Limit, bound);
                Compare(everything, preview, "preview");
            }, seed: Seed, iter: Iterations * 4, threads: 1, print: t => t.ToString());
        }
        finally
        {
            options.TreeBudget = QueryOptions.DefaultTreeBudget;
        }
        // Enough statements for Postgres to have tried the prepared walk's generic plan (after five on a connection).
        Assert.True(walks > 50, $"Only {walks} pages walked.");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A preview stack with changes walks as publishing it does
    // ---------------------------------------------------------------------------------------------------------------

    private abstract record Change(int Layer);

    /// <summary>A page created in a layer (0: the shared drafts) under a page (-1: the case's root), after a sibling when given.</summary>
    private sealed record Create(int Layer, int Parent, int After) : Change(Layer);

    /// <summary>A page moved in a changeset: under another page (Parent ≥ -1), or before or after a page.</summary>
    private sealed record Move(int Layer, int Page, int Parent, int Next, bool Before) : Change(Layer);

    private sealed record TakeDown(int Layer, int Page) : Change(Layer);

    /// <summary>A page created under a new page the layer sees (its own or a shared draft's), so pages go levels deep below one only another layer has.</summary>
    private sealed record CreateBelow(int Layer, int Under) : Change(Layer);

    /// <summary>A page moved in a changeset under a new page of the shared drafts, which the changeset doesn't have.</summary>
    private sealed record MoveBelow(int Layer, int Page, int Under) : Change(Layer);

    /// <summary>A page's slug changed in a layer: the addresses of the pages below it, wherever the layers put them, follow.</summary>
    private sealed record Rename(int Layer, int Page) : Change(Layer);

    /// <summary>
    /// A page's slug cleared in a layer: it has no address in the preview, nor has any page below it. It can't publish without one,
    /// so the layer gets a slug that tells after the preview is read: the published addresses with it are those the preview leaves out.
    /// </summary>
    private sealed record Clear(int Layer, int Page) : Change(Layer);

    /// <summary>
    /// The settings pointed in a layer at another page to mount the stories under: one of the case's, or (<c>Page</c> from its
    /// page count on) a new one the layer sees. Only one layer of a case does, or the settings would conflict.
    /// </summary>
    private sealed record Repoint(int Layer, int Page) : Change(Layer);

    /// <summary>A story created in a layer: its address starts with that of the page the settings point to.</summary>
    private sealed record NewStory(int Layer) : Change(Layer);

    /// <summary>
    /// A page the shared draft created (none published yet) moved right before or after another page in the shared draft
    /// (<c>Next</c> indexes the case's pages, then the shared draft's new ones): it takes that place when it publishes.
    /// </summary>
    private sealed record SharedMove(int Page, int Next, bool Before) : Change(0);

    /// <summary>
    /// Sort-key ties on purpose: <c>Page</c> moved in the lower changeset and <c>Other</c> in the upper one, both after the
    /// last child of <c>Parent</c> (-1: the case's root), so both record the key after its; with <c>Shared</c>, a shared
    /// draft's new page there too (appended at that key when it publishes).
    /// </summary>
    private sealed record Tie(int Parent, int Page, int Other, bool Shared) : Change(1);

    private sealed record StackCase(int[] Parents, Change[] Changes, int Depth, int Limit, int Budget)
    {
        public override string ToString() =>
            $"parents {string.Join(",", Parents)}; depth {Depth}, limit {Limit}, budget {Budget}; {string.Join("; ", Changes.Select(c => c.ToString()))}";
    }

    private static readonly Gen<StackCase> StackCaseGen =
        Gen.Int[3, 14].SelectMany(count => Gen.Select(
            Gen.Int[0, 1000].Array[count].Select(picks => picks.Select((p, i) => i == 0 ? -1 : p % (i + 1) - 1).ToArray()),
            Gen.Frequency(
                (3, Gen.Select(Gen.Int[0, 2], Gen.Int[-1, count - 1], Gen.Int[-1, count - 1], (l, p, a) => (Change)new Create(l, p, a))),
                (4, Gen.Select(Gen.Int[1, 2], Gen.Int[0, count - 1], Gen.Int[-2, count - 1], Gen.Int[0, count - 1], Gen.Bool, (l, page, parent, next, before) => (Change)new Move(l, page, parent, next, before))),
                (1, Gen.Select(Gen.Int[1, 2], Gen.Int[0, count - 1], (l, page) => (Change)new TakeDown(l, page))),
                (2, Gen.Select(Gen.Int[0, 2], Gen.Int[0, 5], (l, under) => (Change)new CreateBelow(l, under))),
                (2, Gen.Select(Gen.Int[1, 2], Gen.Int[0, count - 1], Gen.Int[0, 5], (l, page, under) => (Change)new MoveBelow(l, page, under))),
                (3, Gen.Select(Gen.Int[0, 2], Gen.Int[0, count - 1], (l, page) => (Change)new Rename(l, page))),
                (2, Gen.Select(Gen.Int[0, 2], Gen.Int[0, count - 1], (l, page) => (Change)new Clear(l, page))),
                (3, Gen.Select(Gen.Int[0, 2], Gen.Int[0, count + 5], (l, page) => (Change)new Repoint(l, page))),
                (2, Gen.Select(Gen.Int[0, 2], l => (Change)new NewStory(l))),
                (2, Gen.Select(Gen.Int[0, 7], Gen.Int[0, count + 7], Gen.Bool, (page, next, before) => (Change)new SharedMove(page, next, before))),
                (2, Gen.Select(Gen.Int[-1, count - 1], Gen.Int[0, count - 1], Gen.Int[0, count - 1], Gen.Bool, (parent, a, b, shared) => (Change)new Tie(parent, a, b, shared)))).Array[0, 9],
            Gen.Frequency((2, Gen.Int[0, 2]), (2, Gen.Const(64))),
            Gen.Frequency((2, Gen.Int[1, 3]), (1, Gen.Int[4, 50])),
            Gen.Frequency((2, Gen.Int[1, 4]), (1, Gen.Const(QueryOptions.DefaultTreeBudget))),
            (parents, changes, depth, limit, budget) => new StackCase(parents, changes, depth, limit, budget)));

    [Fact]
    public async Task A_preview_stack_walks_as_publishing_its_layers_in_order_does()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var options = host.Services.GetRequiredService<QueryOptions>();
        var api = new Api(host);
        var home = await api.CreateAndPublishAsync(Landing("home", null));
        var settings = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = home } });
        await api.CreateAndPublishAsync(Story("told"));
        var compared = 0;
        var ties = 0;
        var clears = 0;
        var movedOn = 0L;
        var n = 0;
        // A case whose changesets didn't publish leaves drafts behind (pages created in them, say) that a preview of the
        // shared drafts shows: from then on, only each case's own subtree compares.
        var clean = true;
        try
        {
            await StackCaseGen.SampleAsync(async stack =>
            {
                n++;
                var root = await api.CreateAndPublishAsync(Landing($"case-{n}", home));
                var pages = new List<string>();
                for (var p = 0; p < stack.Parents.Length; p++)
                {
                    pages.Add(await api.CreateAndPublishAsync(Landing($"p{p}", stack.Parents[p] < 0 ? root : pages[stack.Parents[p]])));
                }
                // The stories are below the case's first page, the one its other pages are most often below.
                await api.SendAsync(HttpMethod.Patch, $"entries/{settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = pages[0] } }, HttpStatusCode.OK);
                await api.SendAsync(HttpMethod.Post, $"entries/{settings}/publish", null, HttpStatusCode.OK);
                var stories = new List<string>();
                int? repointed = null;
                var changesets = new List<string>();
                foreach (var title in new[] { "Lower", "Upper" })
                {
                    changesets.Add((string)(await api.SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = title }, HttpStatusCode.Created))["id"]!);
                }
                var shared = new List<string>();
                // Every new page with its layer; how many of the shared drafts' new pages are above each of theirs; the published pages they change.
                var created = new List<(int Layer, string Id)>();
                var depths = new Dictionary<string, int>();
                var drafted = new HashSet<string>();
                var cleared = new HashSet<(int Layer, int Page)>();
                async Task<bool> SlugAsync(int layer, int page, string? slug)
                {
                    var body = new JsonObject { ["set"] = new JsonObject { ["slug"] = slug } };
                    if (layer > 0)
                    {
                        body["changeset"] = changesets[layer - 1];
                    }
                    if ((await api.TrySendAsync(HttpMethod.Patch, $"entries/{pages[page]}", body)).Status != HttpStatusCode.OK)
                    {
                        return false;
                    }
                    if (layer == 0)
                    {
                        drafted.Add(pages[page]);
                    }
                    return true;
                }
                string? Seen(int layer, int pick) => created.Where(c => c.Layer == 0 || c.Layer == layer).ToList() is { Count: > 0 } seen ? seen[pick % seen.Count].Id : null;
                var fresh = 0;
                var tookDown = false;
                foreach (var change in stack.Changes)
                {
                    switch (change)
                    {
                        case CreateBelow below when Seen(below.Layer, below.Under) is { } under:
                        {
                            var body = Landing($"new-{fresh++}", under);
                            if (below.Layer > 0)
                            {
                                body["changeset"] = changesets[below.Layer - 1];
                            }
                            var id = (string)(await api.SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
                            created.Add((below.Layer, id));
                            if (below.Layer == 0)
                            {
                                shared.Add(id);
                                depths[id] = depths.GetValueOrDefault(under) + 1;
                            }
                            break;
                        }
                        case MoveBelow move when Seen(0, move.Under) is { } under:
                            // Under a page below itself is refused.
                            await api.TrySendAsync(HttpMethod.Post, $"entries/{pages[move.Page]}/move", new JsonObject { ["changeset"] = changesets[move.Layer - 1], ["parent"] = under });
                            break;
                        case Rename rename:
                            if (await SlugAsync(rename.Layer, rename.Page, $"r{rename.Page}-{rename.Layer}"))
                            {
                                cleared.Remove((rename.Layer, rename.Page));
                            }
                            break;
                        case Clear clear:
                            if (await SlugAsync(clear.Layer, clear.Page, null))
                            {
                                cleared.Add((clear.Layer, clear.Page));
                            }
                            break;
                        case Repoint repoint when repointed is null || repointed == repoint.Layer:
                        {
                            if ((repoint.Page < pages.Count ? pages[repoint.Page] : Seen(repoint.Layer, repoint.Page - pages.Count)) is not { } page)
                            {
                                break;
                            }
                            var body = new JsonObject { ["set"] = new JsonObject { ["newsPage"] = page } };
                            if (repoint.Layer > 0)
                            {
                                body["changeset"] = changesets[repoint.Layer - 1];
                            }
                            await api.SendAsync(HttpMethod.Patch, $"entries/{settings}", body, HttpStatusCode.OK);
                            repointed = repoint.Layer;
                            break;
                        }
                        case NewStory story:
                        {
                            var body = Story($"story-{n}-{fresh++}");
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
                        case Create create:
                        {
                            var body = Landing($"new-{fresh++}", create.Parent < 0 ? root : pages[create.Parent]);
                            if (create.Layer > 0)
                            {
                                body["changeset"] = changesets[create.Layer - 1];
                            }
                            if (create.After >= 0)
                            {
                                // After a page that may not be a sibling (refused), published or (in the shared draft) not.
                                body["after"] = create.After < pages.Count || shared.Count == 0 ? pages[create.After % pages.Count] : shared[create.After % shared.Count];
                            }
                            var (status, json) = await api.TrySendAsync(HttpMethod.Post, "entries", body);
                            if (status == HttpStatusCode.Created)
                            {
                                var id = (string)json["entry"]!["id"]!;
                                created.Add((create.Layer, id));
                                if (create.Layer == 0)
                                {
                                    shared.Add(id);
                                }
                            }
                            break;
                        }
                        case Move move:
                        {
                            var body = new JsonObject { ["changeset"] = changesets[move.Layer - 1] };
                            if (move.Parent >= -1)
                            {
                                body["parent"] = move.Parent < 0 ? root : pages[move.Parent];
                            }
                            else
                            {
                                body[move.Before ? "before" : "after"] = pages[move.Next];
                            }
                            // Cycles and moves next to a page elsewhere are refused; the walk compares whatever was recorded.
                            await api.TrySendAsync(HttpMethod.Post, $"entries/{pages[move.Page]}/move", body);
                            break;
                        }
                        case Tie tie:
                        {
                            var last = Enumerable.Range(0, stack.Parents.Length).LastOrDefault(i => stack.Parents[i] == tie.Parent, -1);
                            if (last < 0)
                            {
                                break;
                            }
                            var parent = tie.Parent < 0 ? root : pages[tie.Parent];
                            if (tie.Shared)
                            {
                                var (status, json) = await api.TrySendAsync(HttpMethod.Post, "entries", Landing($"new-{fresh++}", parent));
                                if (status == HttpStatusCode.Created)
                                {
                                    var id = (string)json["entry"]!["id"]!;
                                    created.Add((0, id));
                                    shared.Add(id);
                                }
                            }
                            foreach (var (changeset, page) in new[] { (changesets[0], tie.Page), (changesets[1], tie.Other) })
                            {
                                // A page that is the last child itself, or above the parent, is refused.
                                await api.TrySendAsync(HttpMethod.Post, $"entries/{pages[page]}/move",
                                    new JsonObject { ["changeset"] = changeset, ["parent"] = parent, ["after"] = pages[last] });
                            }
                            break;
                        }
                        case SharedMove sharedMove:
                        {
                            if (shared.Count == 0)
                            {
                                break;
                            }
                            var all = pages.Concat(shared).ToList();
                            var body = new JsonObject { [sharedMove.Before ? "before" : "after"] = all[sharedMove.Next % all.Count] };
                            // Next to a page under another parent (or itself) is refused; the walk compares whatever was placed.
                            await api.TrySendAsync(HttpMethod.Post, $"entries/{shared[sharedMove.Page % shared.Count]}/move", body);
                            break;
                        }
                        case TakeDown down:
                            tookDown |= (await api.TrySendAsync(HttpMethod.Post, $"entries/{pages[down.Page]}/unpublish", new JsonObject { ["changeset"] = changesets[down.Layer - 1] })).Status == HttpStatusCode.OK;
                            break;
                    }
                }

                options.TreeBudget = stack.Budget;
                var token = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens",
                    new JsonObject { ["site"] = "main", ["shared"] = true, ["changesets"] = new JsonArray([.. changesets.Select(c => (JsonNode)c)]) }, HttpStatusCode.Created))["secret"]!;
                var bound = 20 + 4 * (pages.Count + stack.Changes.Length + 2);
                Task<List<Item>?> Walk(string? with, string? from) => WalkAsync(async cursor =>
                {
                    var (status, json) = await api.QueryStatusAsync(
                        $"sites/main/tree?depth={stack.Depth}&limit={stack.Limit}&select=slug" + (from is null ? "" : $"&root={from}") +
                        (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), with);
                    return status == HttpStatusCode.NotFound ? null : json;
                }, stack.Limit, from is null ? 100_000 : bound);
                var preview = await Walk(token, root);
                var previewSite = await Walk(token, null);
                var previewRoutes = await api.RoutesAsync($"/case-{n}", token);
                foreach (var (layer, page) in cleared)
                {
                    Assert.True(await SlugAsync(layer, page, $"cleared-{page}"));
                }

                // Publish the layers in order: the shared drafts, then each changeset. A changeset publishing refuses
                // (a page taken down that still has children, say) leaves nothing to compare. The shared draft's new pages
                // publish at their draft keys (moved on past a placed sibling that holds one), each a publish of its own; a
                // stack places them in id order within the layer, so they publish in that order, after the pages above them.
                // Then the settings that may point to one, and the stories below it.
                foreach (var id in drafted.Order(StringComparer.Ordinal).Concat(shared.OrderBy(d => depths.GetValueOrDefault(d)).ThenBy(d => d, StringComparer.Ordinal))
                    .Concat(repointed == 0 ? [settings] : []).Concat(stories))
                {
                    await api.SendAsync(HttpMethod.Post, $"entries/{id}/publish", null, HttpStatusCode.OK);
                }
                foreach (var changeset in changesets)
                {
                    var (status, _) = await api.TrySendAsync(HttpMethod.Post, $"changesets/{changeset}/publish", null);
                    if (status != HttpStatusCode.OK)
                    {
                        await api.ConfirmedAsync($"changesets/{changeset}/abandon");
                        foreach (var later in changesets.SkipWhile(c => c != changeset).Skip(1))
                        {
                            await api.ConfirmedAsync($"changesets/{later}/abandon");
                        }
                        clean = false;
                        return;
                    }
                }
                var rows = await RowsAsync(host, "main", "en");
                // Siblings never share a sort key (finding 21): publishing moves a recorded key a sibling took since right
                // after it, and the preview places the layers' pages the same way, layer by layer.
                ties += Tied(rows) ? 1 : 0;
                movedOn += await MovedOnAsync(host, changesets);
                Compare(Reference(rows, Guid.Parse(root), stack.Depth, null), preview, "preview from the case's root");
                if (clean)
                {
                    Compare(Reference(rows, null, stack.Depth, null), previewSite, "preview from the site's root");
                }
                var published = await Walk(null, root);
                Compare(Reference(rows, Guid.Parse(root), stack.Depth, Reader.Anonymous.Visibility), published, "published");
                var routes = await api.RoutesAsync($"/case-{n}", null);
                routes.RemoveAll(r => r.Contains("/cleared-", StringComparison.Ordinal));
                clears += cleared.Count > 0 ? 1 : 0;
                if (!routes.SequenceEqual(previewRoutes))
                {
                    throw new PropertyFailure($"The preview's addresses: {string.Join(", ", previewRoutes.Except(routes))}; published: {string.Join(", ", routes.Except(previewRoutes))}");
                }
                compared++;
                clean &= !tookDown;
                await TreeColumnsAsync(host);
            }, seed: Seed, iter: Iterations, threads: 1, print: s => s.ToString());
        }
        finally
        {
            options.TreeBudget = QueryOptions.DefaultTreeBudget;
        }
        Assert.True(compared > 0, "No case published its changesets.");
        Assert.True(ties == 0, $"{ties} cases left two siblings with one sort key.");
        // The Tie changes make keys collide on purpose; over a longer run some publish must have moved one on.
        Assert.True(movedOn > 0 || Iterations < 100, "No publish moved a recorded sort key on: the ties didn't happen.");
        Assert.True(clears > 0 || Iterations < 100, "No case compared had a page without a slug.");
    }

    /// <summary>Pages a changeset moved with a position (and no other changeset moved) that publishing gave another key than the recorded one.</summary>
    private static async Task<long> MovedOnAsync(AroniaTestHost host, List<string> changesets)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command("""
            SELECT count(*) FROM aronia.changes c JOIN aronia.placements p ON p.entry_id = c.entry_id
            WHERE c.changeset_id = ANY($1) AND c.kind = 'move' AND c.payload ->> 'sortKey' IS NOT NULL
              AND (c.payload ->> 'parent')::uuid IS NOT DISTINCT FROM p.parent_id AND p.sort_key <> c.payload ->> 'sortKey'
              AND NOT EXISTS (SELECT 1 FROM aronia.changes o WHERE o.entry_id = c.entry_id AND o.changeset_id = ANY($1) AND o.kind = 'move' AND o.changeset_id <> c.changeset_id)
            """);
        command.Bind(changesets.Select(Guid.Parse).ToArray());
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Whether two published siblings share a sort key.</summary>
    private static bool Tied(List<Row> rows) => rows.GroupBy(r => (r.Parent, r.Key)).Any(g => g.Count() > 1);

    /// <summary>The tree index follows the placements (<see cref="Invariants.TreeColumnsSql"/>), for every page of every site.</summary>
    private static async Task TreeColumnsAsync(AroniaTestHost host)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(Invariants.TreeColumnsSql);
        var stale = (long)(await command.ExecuteScalarAsync(Ct))!;
        if (stale != 0)
        {
            throw new PropertyFailure($"{stale} published documents have a parent or sort key that isn't their placement's.");
        }
        await Invariants.CheckSortKeysAsync(connection);
    }

    private static JsonObject Story(string slug) => new()
    {
        ["type"] = "story", ["site"] = "main",
        ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" },
    };

    private static JsonObject Landing(string slug, string? parent)
    {
        var body = new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-01-01" },
        };
        if (parent is not null)
        {
            body["parent"] = parent;
        }
        return body;
    }

    private sealed class Api(AroniaTestHost host)
    {
        public async Task<(HttpStatusCode Status, JsonObject Json)> TrySendAsync(HttpMethod method, string url, JsonNode? body)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
            }
            var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode < 500, $"{method} {url} {body?.ToJsonString()}: {(int)response.StatusCode} {text}");
            return (response.StatusCode, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
        }

        /// <summary>The main site's canonical routes at and below a path, as published or in a preview.</summary>
        public async Task<List<string>> RoutesAsync(string path, string? token)
        {
            var routes = new List<string>();
            string? cursor = null;
            do
            {
                var (status, page) = await QueryStatusAsync("sites/main/routes?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), token);
                Assert.Equal(HttpStatusCode.OK, status);
                routes.AddRange(page["items"]!.AsArray().Select(r => $"{r!["path"]} {r["id"]}").Where(r => r.StartsWith(path + "/", StringComparison.Ordinal)));
                cursor = (string?)page["next"];
            }
            while (cursor is not null);
            return [.. routes.Order(StringComparer.Ordinal)];
        }

        /// <summary>A POST confirmed with its dry run's token (changesets.abandon): the dry run's refusal, if any, is the answer.</summary>
        public async Task<(HttpStatusCode Status, JsonObject Json)> ConfirmedAsync(string url)
        {
            using var dry = await host.Authoring.PostAsync(url + "?dryRun=true", null);
            if (!dry.IsSuccessStatusCode)
            {
                return (dry.StatusCode, JsonNode.Parse(await dry.Content.ReadAsStringAsync())!.AsObject());
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Aronia-Confirm-Token", dry.Headers.GetValues("Aronia-Confirm-Token").Single());
            using var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode < 500, $"POST {url}: {(int)response.StatusCode} {text}");
            return (response.StatusCode, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
        }

        public async Task<JsonObject> SendAsync(HttpMethod method, string url, JsonNode? body, HttpStatusCode expected)
        {
            var (status, json) = await TrySendAsync(method, url, body);
            Assert.True(status == expected, $"{method} {url} {body?.ToJsonString()}: {(int)status} {json.ToJsonString()}");
            return json;
        }

        public async Task<string> CreateAndPublishAsync(JsonObject body)
        {
            var id = (string)(await SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
            await SendAsync(HttpMethod.Post, $"entries/{id}/publish", null, HttpStatusCode.OK);
            return id;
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
    }
}
