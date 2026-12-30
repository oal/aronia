using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.find's <c>q</c> (docs/spec/06-api.md#finding-entries): every word somewhere in one title, in any order, or what
/// entries.search finds, under the filters, sorts, cursors and rights entries.find has without it.
/// </summary>
public sealed class FindByWordsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the indexer until it has read every event: other tests' transactions can hold some back for a moment.</summary>
    private static async Task IndexAsync(AroniaTestHost host)
    {
        for (var tries = 0; tries < 200; tries++)
        {
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.consumers WHERE name = $1 AND position >= (SELECT max(position) FROM aronia.events)", SearchIndexer.Consumer) == 1)
            {
                return;
            }
            await Task.Delay(50, Ct);
        }
        Assert.Fail("The search indexer didn't reach the last event.");
    }

    private static async Task<List<string>> FindAsync(AroniaTestHost host, string q, string rest = "")
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"entries?q={Uri.EscapeDataString(q)}{rest}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            ids.AddRange(page["items"]!.AsArray().Select(i => (string)i!["id"]!));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(ids.Distinct(), ids);
        return ids;
    }

    private static JsonObject Summary(string text) => new() { ["summary"] = text };

    [Fact]
    public async Task Words_are_found_in_any_order_in_a_title_at_once_and_in_the_searchable_fields_once_indexed()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var coat = await Entries.CreateAsync(host, Entries.Article("coat", "The forgotten lighthouse keeper's coat", author, parent: root, extra: Summary("Photo: Ingrid Solberg")));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var berries = await Entries.CreateAndPublishAsync(host, Entries.Article("berries", "Blue Berries", author, parent: root, extra: Summary("A lighthouse in the rain")));
        (await host.Authoring.PostJson($"entries/{berries}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "blabaer", ["heading"] = "Blåbær på øya", ["summary"] = "Plukket ved sjøen" } }))
            .Expect(HttpStatusCode.Created);

        // Before the index has them: titles, drafted or published, in any locale, by parts of words.
        Assert.Equal([coat], await FindAsync(host, "lighthouse coat"));
        Assert.Equal([coat], await FindAsync(host, "  COAT\tlight  "));
        Assert.Equal([berries], await FindAsync(host, "ber"));
        Assert.Equal([berries], await FindAsync(host, "ØYA blåb"));
        // The words must be in one title, not some in each language's.
        Assert.Empty(await FindAsync(host, "berries øya"));
        Assert.Empty(await FindAsync(host, "solberg"));

        await IndexAsync(host);
        Assert.Equal([coat], await FindAsync(host, "solberg ingrid"));
        Assert.Equal([coat], await FindAsync(host, "solberg coat"));
        Assert.Equal([berries], await FindAsync(host, "sjøen"));
        Assert.Equal([berries, coat], await FindAsync(host, "lighthouse"));
        Assert.Equal([berries, coat], await FindAsync(host, "lighthouse", "&limit=1"));
        Assert.Equal([berries], await FindAsync(host, "blåbær", "&locale=en"));

        // The filters and sorts are those without words, a page at a time too.
        Assert.Equal([berries, coat], await FindAsync(host, "lighthouse", "&status=draft"));
        Assert.Equal([berries], await FindAsync(host, "lighthouse", "&status=published"));
        Assert.Equal([berries], await FindAsync(host, "lighthouse", "&status=draft&locale=nb"));
        Assert.Empty(await FindAsync(host, "lighthouse", "&type=author"));
        Assert.Empty(await FindAsync(host, "lighthouse", "&site=main"));
        foreach (var sort in new[] { "title", "-title", "updatedAt", "-updatedAt", "createdAt" })
        {
            var all = (await host.Authoring.GetJson($"entries?sort={sort}&limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!);
            Assert.Equal(all.Where(id => id == coat || id == berries), await FindAsync(host, "lighthouse", $"&sort={sort}&limit=1"));
        }

        foreach (var sort in new[] { "createdAt", "title", "-updatedAt" })
        {
            Assert.Equal(new[] { berries, coat }.Order(), (await FindAsync(host, "lighthouse", $"&parent={root}&sort={sort}")).Order());
            Assert.Equal([coat], await FindAsync(host, "solberg", $"&parent={root}&sort={sort}"));
            Assert.Empty(await FindAsync(host, "solberg", $"&parent={berries}&sort={sort}"));
        }

        // What a draft no longer says isn't found by the published text.
        (await Cs.PatchAsync(host, berries, null, Summary("A jetty in the sun"), "en")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([coat], await FindAsync(host, "lighthouse"));
        Assert.Equal([berries], await FindAsync(host, "jetty"));

        // Deleted entries are found by title alone, as before.
        (await host.Authoring.PostJson($"entries/{coat}/delete")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await FindAsync(host, "solberg"));
        Assert.Empty(await FindAsync(host, "solberg", "&deleted=true"));
    }

    [Fact]
    public async Task Odd_text_is_text_and_what_entries_search_reads_it_as()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        async Task<string> MakeAsync(string slug, string heading, string? summary = null)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            return await Entries.CreateAsync(host, Entries.Article(slug, heading, author, parent: root, extra: summary is null ? null : Summary(summary)));
        }
        var hood = await MakeAsync("hood", "Rain-hood", "hood");
        var rain = await MakeAsync("rain", "Rain", "over the sea");
        var snow = await MakeAsync("snow", "Snow", "keeper of the coat");
        var odd = await MakeAsync("odd", "100%_sure \"best\" - of (C:\\temp)", "the coat keeper");
        await IndexAsync(host);

        Assert.Equal([rain], await FindAsync(host, "rain -hood"));
        Assert.Equal([snow, rain, hood], await FindAsync(host, "rain or snow"));
        Assert.Equal([snow], await FindAsync(host, "\"keeper of the coat\""));
        Assert.Equal([odd], await FindAsync(host, "\"coat keeper"));
        Assert.Equal([odd, snow], await FindAsync(host, "coat keeper"));
        foreach (var piece in new[] { "%", "_", "0%_s", "\\t", "100%_sure \"best\" - of (C:\\temp)", "\"best\"", "\"best", "(c:" })
        {
            Assert.Equal([odd], await FindAsync(host, piece));
        }
        Assert.Contains(hood, await FindAsync(host, "-hood"));
        Assert.Equal([snow], await FindAsync(host, "w", "&type=article"));
        // Nothing to look for is no filter; signs no title has find nothing.
        var all = await FindAsync(host, "");
        foreach (var nothing in new[] { " ", "\t \n", "\"", "\"\"", "\" \"" })
        {
            Assert.Equal(all, await FindAsync(host, nothing));
        }
        foreach (var none in new[] { "%%", "!!", "&|", "':*", "?", "-\"", "zzz" })
        {
            var found = await FindAsync(host, none);
            Assert.True(none == "-\"" ? found.SequenceEqual([odd, hood]) : found.Count == 0, $"{none}: {found.Count}");
        }
        // Longer than entries.search takes: titles alone.
        var longTitle = string.Join(' ', Enumerable.Range(0, 24).Select(i => $"w{i:000}"));
        var long1 = await MakeAsync("long", longTitle);
        Assert.Equal([long1], await FindAsync(host, string.Join("  ", Enumerable.Repeat(longTitle, 4))));
        Assert.Empty(await FindAsync(host, string.Concat(Enumerable.Repeat("coat ", 60)) + "zzz"));
        Assert.Equal([], await FindAsync(host, string.Join(' ', Enumerable.Range(0, 500).Select(i => $"q{i}"))));
    }

    [Fact]
    public async Task A_changesets_view_is_found_by_its_own_drafts_and_not_by_anothers()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var live = await Entries.CreateAndPublishAsync(host, Entries.Article("live", "Harbour", author, parent: root, extra: Summary("granite")));
        var sharedOnly = await Entries.CreateAsync(host, Entries.Article("draft", "Meadow", author, parent: root, extra: Summary("granite")));
        var (mine, other) = (await Cs.CreateAsync(host, "Mine"), await Cs.CreateAsync(host, "Other"));
        (await Cs.PatchAsync(host, live, mine, Summary("sandstone"), "en")).Expect(HttpStatusCode.OK);
        var made = Entries.Article("made", "Orchard", author, parent: root, extra: Summary("sandstone"));
        made["changeset"] = mine;
        var created = await Entries.CreateAsync(host, made);
        await IndexAsync(host);

        foreach (var sort in new[] { "createdAt", "title", "-updatedAt" })
        {
            Assert.Equal(new[] { live, created }.Order(), (await FindAsync(host, "sandstone", $"&changeset={mine}&sort={sort}")).Order());
            Assert.Equal([sharedOnly], await FindAsync(host, "granite", $"&changeset={mine}&sort={sort}"));
            Assert.Equal(new[] { live, sharedOnly }.Order(), (await FindAsync(host, "granite", $"&changeset={other}&sort={sort}")).Order());
            Assert.Equal(new[] { live, sharedOnly }.Order(), (await FindAsync(host, "granite", $"&sort={sort}")).Order());
            Assert.Empty(await FindAsync(host, "sandstone", $"&changeset={other}&sort={sort}"));
            Assert.Empty(await FindAsync(host, "sandstone", $"&sort={sort}"));
        }
    }

    [Fact]
    public async Task Words_find_nothing_the_actor_doesnt_find_without_them()
    {
        const string docs = "docs@example.com", main = "main@example.com", limited = "limited@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{docs}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{docs}:Site"] = "docs",
                [$"Aronia:Access:Grants:{main}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{main}:Site"] = "main",
                [$"Aronia:Access:Grants:{limited}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{limited}:Locales:0"] = "nb",
                [$"Aronia:Access:Grants:{limited}:Types:0"] = "author",
            });
        var (author, root) = await Entries.DocsRootAsync(host);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("granite", "Granite", site: "main"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("stone", "Stone", author, parent: root,
            extra: new JsonObject { ["summary"] = "granite", ["memberNote"] = "confidential" }));
        var restricted = await Entries.CreateAndPublishAsync(host, Entries.Article("hidden", "Hidden", author, parent: root, extra: Summary("granite")));
        (await host.Authoring.PostConfirmed($"entries/{restricted}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Docs work");
        (await Cs.PatchAsync(host, article, changeset, Summary("sandstone"), "en")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);

        async Task<List<string>> AsAsync(string user, FindEntries find)
        {
            var access = host.Services.GetRequiredService<AccessOptions>();
            await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
            var actor = Actor.ForUser(user, access, ["*"]).WithGrants((await AccessGrants.LoadAsync(read.Identity, access, user, null, Ct)).Grants, access);
            return [.. (await host.Executor.ExecuteAsync(find with { Limit = 100 }, new ExecutionOptions(actor))).Items.Select(i => i.Id.ToString())];
        }
        foreach (var sort in new[] { "createdAt", "title", "-updatedAt" })
        {
            Assert.Equal([home], await AsAsync(main, new FindEntries { Q = "granite", Sort = sort }));
            Assert.Equal(new[] { article, restricted }.Order(), (await AsAsync(docs, new FindEntries { Q = "granite", Sort = sort })).Order());
            // Limits by locale and type narrow changes, not reading.
            Assert.Equal(new[] { home, article, restricted }.Order(), (await AsAsync(limited, new FindEntries { Q = "granite", Sort = sort })).Order());
        }
        // A changeset of another site's entries isn't there to be read.
        await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() => AsAsync(main, new FindEntries { Q = "sandstone", Changeset = Guid.Parse(changeset) }));
        foreach (var user in new[] { main, docs, limited })
        {
            var all = await AsAsync(user, new FindEntries());
            foreach (var q in new[] { "granite", "stone", "a", "-zzz", "granite or stone", "home" })
            {
                Assert.Subset(all.ToHashSet(), (await AsAsync(user, new FindEntries { Q = q })).ToHashSet());
            }
            // A field some readers don't get is in no index.
            Assert.Empty(await AsAsync(user, new FindEntries { Q = "confidential" }));
        }
    }
}
