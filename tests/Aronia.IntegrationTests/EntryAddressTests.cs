using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Search;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// The address an entry has in a layer, published or not (docs/spec/06-api.md#the-operation-catalog): <c>entries.get</c>'s <c>sys.address</c> and
/// the summaries' <c>address</c> are where the Query API's preview of that layer has the page, which every case here compares.
/// </summary>
public sealed class EntryAddressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string In(string? changeset, string? locale) =>
        "?limit=100" + (changeset is null ? "" : $"&changeset={changeset}") + (locale is null ? "" : $"&locale={locale}");

    /// <summary>Checks an entry's address in a layer, from every read that gives one, and that a preview of the layer agrees.</summary>
    private static async Task IsAtAsync(AroniaTestHost host, string? expected, string entry, string? changeset = null, string? locale = null, string site = "main")
    {
        var layer = In(changeset, locale).Replace("?limit=100", "?", StringComparison.Ordinal);
        var read = (await host.Authoring.GetJson($"entries/{entry}{layer}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, (string?)read["sys"]!["address"]);
        Assert.True(read["sys"]!.AsObject().ContainsKey("address"));

        var token = changeset is null ? await PreviewTests.PreviewTokenAsync(host, site, shared: true) : await PreviewTests.PreviewTokenAsync(host, site, shared: false, changeset);
        var at = locale ?? "en";
        var seen = await host.Query.GetJson($"entries/{entry}?site={site}&locale={at}", PreviewTests.With(token));
        var previewed = seen.Status == HttpStatusCode.OK && (string?)seen.Json["locale"] == at ? (string?)seen.Json["sys"]!["url"] : null;
        Assert.Equal(expected, previewed);

        var listed = (await host.Authoring.GetJson($"entries{In(changeset, null)}&type={read["type"]}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .FirstOrDefault(i => (string?)i!["id"] == entry && ((string?)i["locale"] ?? "en") == at);
        if (listed is not null)
        {
            Assert.Equal(expected, (string?)listed["address"]);
            Assert.Equal((string?)read["sys"]!["url"], (string?)listed["url"]);
        }
    }

    private static async Task<(string Root, string News, string Settings)> MountedAsync(AroniaTestHost host, string site = "main")
    {
        var root = await Routes.PageAsync(host, "home", site: site);
        var news = await Routes.PageAsync(host, "news", root, site);
        return (root, news, await Routes.SettingsAsync(host, news, site));
    }

    [Fact]
    public async Task A_page_under_a_mount_has_its_address_before_it_is_published_and_follows_its_slug()
    {
        await using var host = await Routes.StartAsync();
        await MountedAsync(host);
        var body = Routes.Story("first");
        body["fields"]!.AsObject().Remove("slug");
        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!;
        var story = (string)created["id"]!;
        Assert.Null((string?)created["sys"]!["address"]);
        await IsAtAsync(host, null, story);

        // The write that gives it one answers with it.
        var written = (await Routes.SlugAsync(host, story, "first")).Expect(HttpStatusCode.OK).Json["entry"]!["sys"]!;
        Assert.Equal(("/news/2027/first", null), ((string?)written["address"], (string?)written["url"]));
        await IsAtAsync(host, "/news/2027/first", story);
        (await Routes.SlugAsync(host, story, "second")).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, "/news/2027/second", story);

        await Routes.PublishAsync(host, story);
        await IsAtAsync(host, "/news/2027/second", story);
        var renamed = (await Routes.SlugAsync(host, story, "third")).Expect(HttpStatusCode.OK).Json["entry"]!["sys"]!;
        Assert.Equal(("/news/2027/third", "/news/2027/second"), ((string?)renamed["address"], (string?)renamed["url"]));
        await IsAtAsync(host, "/news/2027/third", story);

        // As published, whatever is drafted now.
        var version = (await host.Authoring.GetJson($"entries/{story}/versions?kind=published")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"];
        var asPublished = (await host.Authoring.GetJson($"entries/{story}@{version}")).Expect(HttpStatusCode.OK).Json["sys"]!;
        Assert.Equal("/news/2027/second", (string?)asPublished["address"]);
    }

    [Fact]
    public async Task A_page_without_an_address_names_the_fields_it_still_needs_for_one()
    {
        await using var host = await Routes.StartAsync();
        var (root, _, _) = await MountedAsync(host);
        static string? Needs(JsonNode sys) => sys["addressNeeds"] is JsonArray needs ? string.Join(",", needs.Select(n => (string?)n)) : null;
        async Task<JsonNode> SetAsync(string entry, string field, JsonNode? value) =>
            (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { [field] = value } })).Expect(HttpStatusCode.OK).Json["entry"]!["sys"]!;

        var body = Routes.Story("first");
        body["fields"]!.AsObject().Remove("slug");
        body["fields"]!.AsObject().Remove("publishedOn");
        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!;
        var story = (string)created["id"]!;
        Assert.Equal("publishedOn,slug", Needs(created["sys"]!));
        Assert.Equal("publishedOn", Needs(await SetAsync(story, "slug", "first")));
        var written = await SetAsync(story, "publishedOn", "2027-03-01");
        Assert.Null(Needs(written));
        Assert.Equal("/news/2027/first", (string?)written["address"]);

        // A page in the tree needs its slug; the site's root doesn't.
        var under = Entries.LandingPage("under", site: "main", parent: root);
        under["fields"]!.AsObject().Remove("slug");
        Assert.Equal("slug", Needs((await host.Authoring.PostJson("entries", under)).Expect(HttpStatusCode.Created).Json["entry"]!["sys"]!));
        Assert.Null(Needs((await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json["sys"]!));
    }

    [Fact]
    public async Task A_page_lacking_only_its_mount_names_no_field()
    {
        await using var host = await Routes.StartAsync();
        var story = await Entries.CreateAsync(host, Routes.Story("early"));
        var sys = (await host.Authoring.GetJson($"entries/{story}")).Expect(HttpStatusCode.OK).Json["sys"]!.AsObject();
        Assert.Null((string?)sys["address"]);
        Assert.False(sys.ContainsKey("addressNeeds"));
    }

    [Fact]
    public async Task A_page_has_an_address_under_a_mount_that_was_never_published_and_none_without_a_mount()
    {
        await using var host = await Routes.StartAsync();
        var root = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var story = await Entries.CreateAsync(host, Routes.Story("early"));
        await IsAtAsync(host, null, story);

        var news = await Entries.CreateAsync(host, Entries.LandingPage("news", site: "main", parent: root));
        await Entries.CreateAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news } });
        await IsAtAsync(host, "/news", news);
        await IsAtAsync(host, "/news/2027/early", story);

        // A changeset is previewed without the shared draft, so what is made there has no mount yet, and what it doesn't draft no page.
        var changeset = await Cs.CreateAsync(host);
        var there = await Entries.CreateAsync(host, Routes.Story("there").With("changeset", changeset));
        await IsAtAsync(host, null, there, changeset);
        await IsAtAsync(host, null, story, changeset);
        (await host.Authoring.GetJson($"entries/{there}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task A_changeset_that_renames_moves_or_takes_down_pages_gives_them_its_own_addresses()
    {
        await using var host = await Routes.StartAsync();
        var (root, news, _) = await MountedAsync(host);
        var other = await Routes.PageAsync(host, "other", root);
        var child = await Routes.PageAsync(host, "child", news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("live"));
        var changeset = await Cs.CreateAsync(host);

        (await Routes.SlugAsync(host, story, "renamed", changeset)).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, "/news/2027/renamed", story, changeset);
        await IsAtAsync(host, "/news/2027/live", story);

        // The section moves: the pages below it follow there, drafted or not, and stay where they are elsewhere.
        (await Routes.MoveAsync(host, news, new JsonObject { ["parent"] = other, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var added = await Entries.CreateAsync(host, Routes.Story("added").With("changeset", changeset));
        await IsAtAsync(host, "/other/news/child", child, changeset);
        await IsAtAsync(host, "/other/news/2027/renamed", story, changeset);
        await IsAtAsync(host, "/other/news/2027/added", added, changeset);
        await IsAtAsync(host, "/news/child", child);

        (await host.Authoring.PostConfirmed($"entries/{child}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, null, child, changeset);
        await IsAtAsync(host, "/news/child", child);
    }

    [Fact]
    public async Task Each_locale_has_its_own_address()
    {
        await using var host = await Routes.StartAsync();
        await MountedAsync(host, "docs");
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello", site: "docs", locale: "en"));
        await IsAtAsync(host, null, story, locale: "nb", site: "docs");
        (await host.Authoring.PostJson($"entries/{story}/locales", new JsonObject { ["locale"] = "nb", ["target"] = "shared" })).Expect(HttpStatusCode.Created);
        (await Cs.PatchAsync(host, story, null, new JsonObject { ["slug"] = "hei", ["heading"] = "Hei" }, "nb")).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, "/nb/news/2027/hei", story, locale: "nb", site: "docs");
        await IsAtAsync(host, "/en/news/2027/hello", story, locale: "en", site: "docs");
    }

    [Fact]
    public async Task An_entry_is_at_its_address_again_where_it_is_restored_and_after_the_model_moved_on()
    {
        await using var host = await Routes.StartAsync();
        await MountedAsync(host);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("back"));
        (await Routes.SlugAsync(host, story, "again")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{story}/delete", new JsonObject())).Expect(HttpStatusCode.OK);
        // A changeset that restores it has a page for it only once it drafts one there.
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{story}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, null, story, changeset);

        // Restored now, it comes back with its shared draft.
        (await host.Authoring.PostJson($"entries/{story}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        await IsAtAsync(host, "/news/2027/again", story);

        var drafted = await Entries.CreateAsync(host, Routes.Story("drafted"));
        await OlderHostTests.ApplyNewerAsync(host, m => OlderHostTests.Rename(m, "story", "heading", "title"));
        await IsAtAsync(host, "/news/2027/drafted", drafted);
    }

    /// <summary>A part no page shows but one that was never published: the pages that use it are found by their address.</summary>
    [Fact]
    public async Task Where_used_and_search_give_the_address_of_a_page_that_was_never_published()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("draft", "Unseen zebra", author, parent: root));
        var uses = (await host.Authoring.GetJson($"entries/{author}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var summary = uses.Single(u => (string?)u!["from"]!["id"] == article)!["summary"]!;
        Assert.Equal(("/en/draft", null), ((string?)summary["address"], (string?)summary["url"]));

        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var hit = (await host.Authoring.GetJson("entries/search?q=zebra")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single()!["entry"]!;
        Assert.Equal((article, "/en/draft"), ((string?)hit["id"], (string?)hit["address"]));
    }

    /// <summary>The slug itself, and a field the route is made of (<c>/{publishedOn:yyyy}/{slug}</c>).</summary>
    [Theory]
    [InlineData("slug")]
    [InlineData("publishedOn")]
    public async Task An_actor_that_withholds_personal_data_is_told_no_drafted_address_made_of_it(string personal)
    {
        await using var host = await Routes.StartAsync();
        await MountedAsync(host);
        await OlderHostTests.ApplyNewerAsync(host, m => OlderHostTests.Field(m, "story", personal)["personalData"] = true);
        var drafted = Guid.Parse(await Entries.CreateAsync(host, Routes.Story("drafted")));
        var known = Guid.Parse(await Entries.CreateAndPublishAsync(host, Routes.Story("known")));
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        async Task<(string? Read, string? Listed)> ToldAsync(Guid entry, bool withholds)
        {
            var options = new ExecutionOptions(Actor.LocalDeveloper("test") with { WithholdsPersonalData = withholds });
            var read = await executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(entry) }, options, Ct);
            var listed = await executor.ExecuteAsync(new FindEntries { Type = ["story"] }, options, Ct);
            return (read.Sys.Address, listed.Items.Single(i => i.Id == entry).Address);
        }

        Assert.Equal(("/news/2027/drafted", "/news/2027/drafted"), await ToldAsync(drafted, withholds: false));
        Assert.Equal((null, null), await ToldAsync(drafted, withholds: true));
        // Where it is published is on the site for everyone.
        Assert.Equal(("/news/2027/known", "/news/2027/known"), await ToldAsync(known, withholds: true));
        (await Routes.SlugAsync(host, known.ToString(), "secret")).Expect(HttpStatusCode.OK);
        Assert.Equal((null, null), await ToldAsync(known, withholds: true));
    }

    [Fact]
    public async Task Someone_who_may_not_read_content_is_told_the_published_address_only()
    {
        await using var host = await Routes.StartAsync();
        await MountedAsync(host);
        var story = Guid.Parse(await Entries.CreateAndPublishAsync(host, Routes.Story("known")));
        var writer = Actor.LocalDeveloper("test") with { Permissions = [.. Permissions.BuiltIn.Where(p => p != Permissions.ContentRead)] };
        var answer = await host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(new UpdateEntry { Entry = new EntryRef(story), Set = new JsonObject { ["slug"] = "secret" }, Target = "shared" },
            new ExecutionOptions(writer), Ct);
        Assert.Equal("/news/2027/known", answer.Entry.Sys.Address);
        Assert.Equal("/news/2027/secret", (await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(story) })).Sys.Address);
    }
}
