using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A preview stack gives every page the address publishing its layers in order would (docs/spec/03-content-model.md#preview),
/// also where no layer alone has it: pages further down below a page another layer has (#283), and pages below a mount that
/// one layer repoints while another renames a page (#301).
/// </summary>
public sealed class PreviewStackAddressTests
{
    /// <summary>A stack of the shared drafts and two changesets on a site, compared with publishing them in that order.</summary>
    private sealed class Stack(AroniaTestHost host, string site, string lower, string upper)
    {
        private readonly List<string> _shared = [];

        public string Lower => lower;

        public string Upper => upper;

        public static async Task<Stack> CreateAsync(AroniaTestHost host, string site = "main") =>
            new(host, site, await Cs.CreateAsync(host, "Lower"), await Cs.CreateAsync(host, "Upper"));

        /// <summary>An entry the shared draft (null) or a changeset creates.</summary>
        public async Task<string> NewAsync(JsonObject body, string? changeset = null)
        {
            var id = await Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
            if (changeset is null)
            {
                _shared.Add(id);
            }
            return id;
        }

        public Task<string> PageAsync(string slug, string parent, string? changeset = null) => NewAsync(Entries.LandingPage(slug, "New " + slug, site, parent), changeset);

        public async Task MoveAsync(string page, string parent, string changeset) =>
            (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = parent, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        public async Task SetAsync(string entry, string? changeset, JsonObject set)
        {
            (await Cs.PatchAsync(host, entry, changeset, set)).Expect(HttpStatusCode.OK);
            if (changeset is null && !_shared.Contains(entry))
            {
                _shared.Add(entry);
            }
        }

        public Task RenameAsync(string page, string slug, string? changeset) => SetAsync(page, changeset, new JsonObject { ["slug"] = slug });

        /// <summary>The pages by address in the stack, which publishing the layers in order gives too; so does every listing's <c>sys.url</c>.</summary>
        public async Task<Dictionary<string, string>> AddressesAsync()
        {
            var preview = await ReadAsync(await PreviewTests.PreviewTokenAsync(host, site, shared: true, lower, upper));
            foreach (var entry in _shared)
            {
                await Routes.PublishAsync(host, entry);
            }
            foreach (var changeset in new[] { lower, upper })
            {
                (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
            }
            var published = await ReadAsync(null);
            Assert.Equal(published.Order(StringComparer.Ordinal), preview.Order(StringComparer.Ordinal));
            return preview.Where(l => l.StartsWith("route ", StringComparison.Ordinal)).Select(l => l.Split(' ')).ToDictionary(l => l[1], l => l[2]);
        }

        private async Task<List<string>> ReadAsync(string? token)
        {
            Task<Reply> GetAsync(string url) => token is null ? host.Query.GetJson(url) : host.Query.GetJson(url, PreviewTests.With(token));
            var lines = new List<string>();
            foreach (var route in (await GetAsync($"sites/{site}/routes?limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())
            {
                lines.Add($"route {route!["path"]} {route["id"]}");
                var found = (await GetAsync($"sites/{site}/resolve?path={Uri.EscapeDataString((string)route["path"]!)}")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal((string?)route["id"], (string?)found["entry"]?["id"]);
            }
            foreach (var type in new[] { "landingPage", "story", "article" })
            {
                foreach (var locale in site == "docs" ? ["en", "nb"] : new[] { "en" })
                {
                    lines.AddRange((await GetAsync($"entries?site={site}&type={type}&locale={locale}&limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                        .Select(i => $"{locale} {i!["id"]} {i["sys"]!["url"]?.ToJsonString() ?? "null"}"));
                }
            }
            return lines;
        }
    }

    [Fact]
    public async Task Pages_far_below_one_only_another_layer_has_get_its_address()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var stack = await Stack.CreateAsync(host);
        var x = await stack.PageAsync("x", a);
        var y = await stack.PageAsync("y", x, stack.Lower);
        var z = await stack.PageAsync("z", y, stack.Lower);
        var deeper = await stack.PageAsync("deeper", z, stack.Lower);

        var at = await stack.AddressesAsync();

        Assert.Equal((y, z, deeper), (at["/a/x/y"], at["/a/x/y/z"], at["/a/x/y/z/deeper"]));
    }

    /// <summary>A changeset moves published pages, one below the other, below a page only the shared drafts have; what is published or drafted below them follows.</summary>
    [Fact]
    public async Task Pages_moved_below_one_only_another_layer_has_take_theirs_along()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var (a, b, c) = (await Routes.PageAsync(host, "a", root), await Routes.PageAsync(host, "b", root), await Routes.PageAsync(host, "c", root));
        var below = await Routes.PageAsync(host, "below", c);
        var stack = await Stack.CreateAsync(host);
        var x = await stack.PageAsync("x", a);
        await stack.MoveAsync(b, x, stack.Lower);
        await stack.MoveAsync(c, b, stack.Lower);
        var fresh = await stack.PageAsync("fresh", below, stack.Lower);
        var upper = await stack.PageAsync("upper", below, stack.Upper);

        var at = await stack.AddressesAsync();

        Assert.Equal((c, below), (at["/a/x/b/c"], at["/a/x/b/c/below"]));
        Assert.Equal((fresh, upper), (at["/a/x/b/c/below/fresh"], at["/a/x/b/c/below/upper"]));
    }

    /// <summary>
    /// The upper changeset has the page and the one below it in a locale, but the page's address there needs the parent's
    /// variant, which only the lower one adds: only the merged stack gives the page a route in the locale.
    /// </summary>
    [Fact]
    public async Task A_page_whose_parent_has_a_route_in_a_locale_only_in_the_merged_stack_has_one_too()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, root);
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Page", author, parent: section));
        var stack = await Stack.CreateAsync(host, "docs");
        async Task AddNbAsync(string entry, string slug, string changeset) =>
            (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug }, ["changeset"] = changeset }))
                .Expect(HttpStatusCode.Created);
        await AddNbAsync(section, "seksjon", stack.Lower);
        await AddNbAsync(page, "side", stack.Upper);
        var below = await stack.NewAsync(Entries.Article("under", "Under", author, parent: page, locale: "nb"), stack.Upper);

        var at = await stack.AddressesAsync();

        Assert.Equal((page, below), (at["/nb/seksjon/side"], at["/nb/seksjon/side/under"]));
    }

    /// <summary>The upper changeset renames the page a page was below, or puts the page back: the addresses it derives from the published tree don't count.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_a_lower_layer_moves_is_not_left_where_the_upper_one_derives_it(bool back)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var (a, g) = (await Routes.PageAsync(host, "a", root), await Routes.PageAsync(host, "g", root));
        var c = await Routes.PageAsync(host, "c", await Routes.PageAsync(host, "b", a));
        var below = await Routes.PageAsync(host, "below", c);
        var stack = await Stack.CreateAsync(host);
        await stack.MoveAsync(c, g, stack.Lower);
        if (back)
        {
            await stack.MoveAsync(c, a, stack.Upper);
        }
        else
        {
            await stack.RenameAsync(a, "a2", stack.Upper);
        }

        var at = await stack.AddressesAsync();

        Assert.Equal((c, below), back ? (at["/a/c"], at["/a/c/below"]) : (at["/g/c"], at["/g/c/below"]));
    }

    private sealed record Mounted(string Root, string News, string Other, string Settings, string Told);

    private static async Task<Mounted> MountAsync(AroniaTestHost host)
    {
        var root = await Routes.PageAsync(host, "home");
        var (news, other) = (await Routes.PageAsync(host, "news", root), await Routes.PageAsync(host, "other", root));
        var settings = await Routes.SettingsAsync(host, news);
        return new Mounted(root, news, other, settings, await Entries.CreateAndPublishAsync(host, Routes.Story("told")));
    }

    /// <summary>One layer points the mount at another page, and the other only renames the page it was at, or the one it goes to; whichever is on top.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Stories_are_below_the_page_the_merged_settings_point_to(bool repointedBelow, bool renamesOld)
    {
        await using var host = await Routes.StartAsync();
        var page = await MountAsync(host);
        var stack = await Stack.CreateAsync(host);
        var (repoints, renames) = repointedBelow ? (stack.Lower, stack.Upper) : (stack.Upper, stack.Lower);
        await stack.SetAsync(page.Settings, repoints, new JsonObject { ["newsPage"] = page.Other });
        await stack.RenameAsync(renamesOld ? page.News : page.Other, "renamed", renames);
        var shared = await stack.NewAsync(Routes.Story("shared"));
        var (lower, upper) = (await stack.NewAsync(Routes.Story("lower"), stack.Lower), await stack.NewAsync(Routes.Story("upper"), stack.Upper));

        var at = await stack.AddressesAsync();

        var mount = renamesOld ? "/other" : "/renamed";
        Assert.Equal((page.Told, shared, lower, upper), (at[mount + "/2027/told"], at[mount + "/2027/shared"], at[mount + "/2027/lower"], at[mount + "/2027/upper"]));
    }

    /// <summary>The mount's page gets its address only in the merged stack: the changeset moves it below a page only the shared drafts have.</summary>
    [Fact]
    public async Task Stories_follow_a_mount_page_moved_below_one_only_another_layer_has()
    {
        await using var host = await Routes.StartAsync();
        var page = await MountAsync(host);
        var stack = await Stack.CreateAsync(host);
        var x = await stack.PageAsync("x", page.Other);
        await stack.MoveAsync(page.News, x, stack.Lower);
        var (lower, upper) = (await stack.NewAsync(Routes.Story("lower"), stack.Lower), await stack.NewAsync(Routes.Story("upper"), stack.Upper));

        var at = await stack.AddressesAsync();

        Assert.Equal((page.Told, lower, upper), (at["/other/x/news/2027/told"], at["/other/x/news/2027/lower"], at["/other/x/news/2027/upper"]));
    }

    /// <summary>Nothing is mounted yet: a changeset points the settings at a page only the shared drafts have, so no layer alone has a mount.</summary>
    [Fact]
    public async Task Stories_are_below_a_mount_no_layer_has_alone()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject() });
        var stack = await Stack.CreateAsync(host);
        var news = await stack.PageAsync("news", root);
        await stack.SetAsync(settings, stack.Lower, new JsonObject { ["newsPage"] = news });
        var story = await stack.NewAsync(Routes.Story("told"), stack.Lower);

        Assert.Equal(story, (await stack.AddressesAsync())["/news/2027/told"]);
    }
}
