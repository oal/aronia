using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Lists carry <c>l:{site}:{type}:{locale}</c> (docs/spec/06-api.md#caching), and every publish of an entry emits the tags of
/// the lists it is or was live in, so a cached list that doesn't show it yet (a new entry, an edit that moves it into a
/// filter or a page) is purged too.
/// </summary>
public sealed class ListTagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The cache tags of the events of a type (of the entry, when given), newest first.</summary>
    private static async Task<List<string[]>> EventTagsAsync(AroniaTestHost host, string type, string? entry = null)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT cache_tags FROM aronia.events WHERE type = $1 AND ($2::uuid IS NULL OR entry_id = $2::uuid) ORDER BY position DESC",
            type, entry is null ? null : Guid.Parse(entry));
        var result = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(TestDb.Texts(reader, 0));
        }
        return result;
    }

    private static List<string> ListTags(IEnumerable<string> tags) => [.. tags.Where(t => t.StartsWith("l:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private static List<string> Tags(JsonObject response) => JsonAssert.Strings(response["meta"]!["cacheTags"]).Select(t => t!).ToList();

    [Fact]
    public async Task Publishing_a_new_entry_emits_the_list_tags_of_each_site_and_locale_that_lists_it()
    {
        await using var host = await Hosts.StartAsync();

        // A shared entry is in the lists of every site of the model (another host may serve a site this one doesn't), and
        // a site with nb lists it there too, where nb falls back to en.
        var (author, root) = await Entries.DocsRootAsync(host);
        Assert.Equal([
            "l:canonical:author:en", "l:canonical:author:nb", "l:docs:author:en", "l:docs:author:nb", "l:hosts:author:en", "l:hosts:author:nb",
            "l:main:author:en", "l:redirecting:author:en", "l:redirecting:author:nb",
        ], ListTags((await EventTagsAsync(host, "entry.published", author))[0]));

        // A page of one site, live in en: its site's lists in en, and in nb through the fallback.
        Assert.Equal(["l:docs:article:en", "l:docs:article:nb"], ListTags((await EventTagsAsync(host, "entry.published", root))[0]));

        // Live only in nb: en's lists don't fall back to nb, so they keep their tags.
        var nb = await Entries.CreateAndPublishAsync(host, Entries.Article("hjem", "Hjem", author, locale: "nb"));
        Assert.Equal(["l:docs:article:nb"], ListTags((await EventTagsAsync(host, "entry.published", nb))[0]));

        // The tags are the ones the lists carry, letter for letter.
        foreach (var (site, type, locale) in new[] { ("docs", "article", "en"), ("docs", "article", "nb"), ("main", "author", "en"), ("docs", "author", "nb") })
        {
            var list = (await host.Query.GetJson($"entries?site={site}&type={type}&locale={locale}")).Expect(HttpStatusCode.OK).Json;
            Assert.Contains($"l:{site}:{type}:{locale}", Tags(list));
        }
    }

    [Fact]
    public async Task A_type_without_variants_is_in_its_sites_lists_in_every_locale()
    {
        // Its one part makes a document in each locale of the site, and the list in each reads it.
        await using var host = await Hosts.StartAsync();
        var docs = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        Assert.Equal(["l:docs:landingPage:en", "l:docs:landingPage:nb"], ListTags((await EventTagsAsync(host, "entry.published", docs))[0]));
        var main = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        Assert.Equal(["l:main:landingPage:en"], ListTags((await EventTagsAsync(host, "entry.published", main))[0]));
        var list = (await host.Query.GetJson("entries?site=docs&type=landingPage&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([docs], list["items"]!.AsArray().Select(i => (string)i!["id"]!));
        Assert.Contains("l:docs:landingPage:nb", Tags(list));
    }

    [Fact]
    public async Task Editing_unpublishing_and_deleting_an_entry_emit_its_list_tags()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));
        string[] both = ["l:docs:article:en", "l:docs:article:nb"];

        // An edit: a list may filter or sort on any field, so it is purged whether or not the entry is on it.
        (await host.Authoring.PatchJson($"entries/{child}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{child}/publish")).Expect(HttpStatusCode.OK);
        var published = await EventTagsAsync(host, "entry.published", child);
        Assert.Equal(2, published.Count);
        Assert.Equal(both, ListTags(published[0]));

        // Taken down: the lists it was in.
        (await host.Authoring.PostJson($"entries/{child}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal(both, ListTags(Assert.Single(await EventTagsAsync(host, "entry.unpublished", child))));

        // Deleted while live: the same.
        (await host.Authoring.PostJson($"entries/{child}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{child}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(both, ListTags(Assert.Single(await EventTagsAsync(host, "entry.deleted", child))));

        // A changeset's publish carries its entries' list tags (and so its revalidation does).
        var changeset = await Cs.CreateAsync(host);
        var created = (string)(await host.Authoring.PostJson("entries", Entries.Article("later", "Later", author, parent: root).Also(b => b["changeset"] = changeset)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(both, ListTags((await EventTagsAsync(host, "changeset.published"))[0]));
        Assert.Equal(both, ListTags(Assert.Single(await EventTagsAsync(host, "entry.published", created))));
    }

    [Fact]
    public async Task A_visibility_change_purges_the_lists_and_counts_the_entry_comes_into_and_leaves()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Hiking" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        async Task<JsonObject> ReadAsync(string query) => (await host.Query.GetJson(query)).Expect(HttpStatusCode.OK).Json;
        async Task SetAsync(string entry, string visibility) =>
            (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);

        // Each read shows one item while the entry is public and none while it isn't, and carries a tag of each change.
        // A shared entry is in every site's lists, and nb's list shows the article through the fallback.
        foreach (var (entry, query) in new[]
        {
            (tag, "entries?site=docs&type=tag&locale=en"),
            (tag, "entries/counts?site=docs&type=article&by=tags&locale=en"),
            (article, "entries/counts?site=docs&type=article&by=tags&locale=en"),
            (article, "entries/counts?site=docs&type=article&by=tags&locale=nb"),
        })
        {
            foreach (var (visibility, items) in new[] { ("members", 0), ("public", 1) })
            {
                var cached = await ReadAsync(query);
                Assert.Equal(1 - items, cached["items"]!.AsArray().Count);
                await SetAsync(entry, visibility);
                Assert.Equal(items, (await ReadAsync(query))["items"]!.AsArray().Count);
                // By a list's own tag: neither an entry that isn't shown nor one that was only counted has its e: there.
                Assert.NotEmpty(ListTags((await EventTagsAsync(host, "entry.visibilityChanged", entry))[0].Intersect(Tags(cached))));
            }
        }
    }

    [Fact]
    public async Task A_cached_list_page_is_purged_by_the_publish_that_changes_it()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var early = await Entries.CreateAndPublishAsync(host, Entries.Article("early", "Early", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-01-01" }));
        var late = await Entries.CreateAndPublishAsync(host, Entries.Article("late", "Late", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-05-01" }));
        const string newest = "entries?site=docs&type=article&sort=-publishedOn&limit=1";

        // The newest article, one to a page: the page carries the list's tag and its item's, not the others'.
        var before = (await host.Query.GetJson(newest)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(late, (string?)before["items"]![0]!["id"]);
        Assert.DoesNotContain($"e:{early}", Tags(before));

        // An edit that moves an entry onto the page: its event shares a tag with the page.
        (await host.Authoring.PatchJson($"entries/{early}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-09-01" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{early}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains("l:docs:article:en", (await EventTagsAsync(host, "entry.published", early))[0].Intersect(Tags(before)));
        var edited = (await host.Query.GetJson(newest)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(early, (string?)edited["items"]![0]!["id"]);

        // A new entry, which no cached response names: the same, in nb's list too.
        var nbBefore = (await host.Query.GetJson(newest + "&locale=nb")).Expect(HttpStatusCode.OK).Json;
        var fresh = await Entries.CreateAndPublishAsync(host, Entries.Article("fresh", "Fresh", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-12-01" }));
        var tags = (await EventTagsAsync(host, "entry.published", fresh))[0];
        Assert.Contains("l:docs:article:en", tags.Intersect(Tags(edited)));
        Assert.Contains("l:docs:article:nb", tags.Intersect(Tags(nbBefore)));
        Assert.Equal(fresh, (string?)(await host.Query.GetJson(newest)).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]);
    }
}
