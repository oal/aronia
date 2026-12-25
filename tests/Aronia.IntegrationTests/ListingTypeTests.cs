using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a listing's types are (docs/spec/05-storage.md#read-model-query-api): a type named twice, or by its former key too, is listed once, and
/// a listing that names none shows everything stored, a type the host doesn't know included.
/// </summary>
public sealed class ListingTypeTests
{
    private static JsonObject Tag(string label) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } };

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<BilingualTestModel>(cms => cms.AddSite<BilingualMainSite>().AddSite<DocsSite>());

    /// <summary>In pages of more than one too: with one row a page, the cursor steps over a row that comes again.</summary>
    [Theory]
    [InlineData("landingPage,landingPage", 1)]
    [InlineData("landingPage,landingPage", 3)]
    // label is tag's former key.
    [InlineData("tag,label", 3)]
    [InlineData("landingPage,tag,label,landingPage", 3)]
    public async Task A_type_named_twice_lists_its_entries_once(string types, int limit)
    {
        // nb falls back to en, so the page is merged.
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main"));
        List<string> ids =
        [
            root,
            await Entries.CreateAndPublishAsync(host, Tag("One")),
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: root)),
            await Entries.CreateAndPublishAsync(host, Tag("Two")),
        ];
        var expected = types.Contains("tag", StringComparison.Ordinal) ? types.Contains("landingPage", StringComparison.Ordinal) ? 4 : 2 : 2;

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"entries?site=main&locale=nb&type={types}&limit={limit}&count=exact" + (cursor is null ? "" : $"&cursor={cursor}")))
                .Expect(HttpStatusCode.OK).Json;
            Assert.Equal(expected, (long)page["total"]!);
            seen.AddRange(page["items"]!.AsArray().Select(i => (string)i!["id"]!));
            cursor = (string?)page["next"];
            Assert.True(seen.Count <= ids.Count, "the pages don't end");
        }
        while (cursor is not null);

        Assert.Equal(expected, seen.Count);
        Assert.Equal(expected, seen.Distinct().Count());
    }

    /// <summary>A newer host may have stored a type this one doesn't know.</summary>
    [Fact]
    public async Task A_listing_of_all_types_shows_one_the_host_does_not_know()
    {
        await using var host = await StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main"));
        var unknown = await Entries.CreateAndPublishAsync(host, Tag("One"));
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync(db.Of("UPDATE aronia.published_documents SET type = 'ghost' WHERE entry_id = $1::uuid",
                "UPDATE published_documents SET type = 'ghost' WHERE entry_id = $1"), unknown);
        }

        var page = (await host.Query.GetJson("entries?site=main&locale=nb&count=exact")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(2, (long)page["total"]!);
        Assert.Contains(page["items"]!.AsArray(), item => (string)item!["id"]! == unknown);
        Assert.Equal(2, page["items"]!.AsArray().Count);
    }
}
