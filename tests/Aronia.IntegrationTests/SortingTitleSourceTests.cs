using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.IntegrationTests.Reading;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The title source is chosen by whether a draft document exists, for both the sort key and the text <c>entries.find</c>
/// shows and matches with <c>q</c>; and a chosen locale never overrides a type without variants' default-locale key.
/// </summary>
public sealed class SortingTitleSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());

    [Theory]
    [InlineData("clearable", "name", null)]
    [InlineData("unmarked", "label", "")]
    public async Task A_draft_document_with_a_null_or_blank_title_keeps_the_draft_as_its_title_source(string type, string field, string? cleared)
    {
        await using var host = await StartAsync();
        async Task<string> CreateAsync(string title)
        {
            var body = new JsonObject { ["type"] = type, ["site"] = "main", ["fields"] = new JsonObject { [field] = title } };
            return await Entries.CreateAndPublishAsync(host, body);
        }
        async Task<string[]> OrderAsync(HashSet<string> ids, string suffix, bool descending)
        {
            var items = (await host.Authoring.GetJson($"entries?type={type}&sort={(descending ? "-" : "")}title{suffix}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }
        async Task<JsonObject> ItemAsync(HashSet<string> ids, string? changeset = null)
        {
            var query = $"entries?type={type}&limit=50" + (changeset is null ? "" : $"&changeset={changeset}");
            var items = (await host.Authoring.GetJson(query)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return (JsonObject)items.Single(i => ids.Contains((string)i!["id"]!))!;
        }
        async Task<string[]> FindAsync(string q, string? changeset = null)
        {
            var query = $"entries?type={type}&q={Uri.EscapeDataString(q)}" + (changeset is null ? "" : $"&changeset={changeset}");
            var items = (await host.Authoring.GetJson(query)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!)];
        }

        JsonObject Clear(string field) => new() { [field] = cleared is null ? null : cleared };
        // Shared drafts: a published entry's draft document exists with a null/blank title; it must not fall back to the
        // published title. A layer that drafts only a tagline on an untouched-before entry still shows its title.
        var shared = new HashSet<string>
        {
            await CreateAsync("Alta"), await CreateAsync("Bergen"), await CreateAsync("Cork"),
        };
        var sharedIds = shared.ToArray();
        (await Cs.PatchAsync(host, sharedIds[0], null, Clear(field), "en")).Expect(HttpStatusCode.OK);
        Assert.Equal([sharedIds[1], sharedIds[2], sharedIds[0]], await OrderAsync(shared, "", descending: false));
        Assert.Equal([sharedIds[1], sharedIds[2], sharedIds[0]], await OrderAsync(shared, "&locale=en", descending: false));
        Assert.Equal([sharedIds[2], sharedIds[1], sharedIds[0]], await OrderAsync(shared, "", descending: true));
        Assert.Equal([sharedIds[2], sharedIds[1], sharedIds[0]], await OrderAsync(shared, "&locale=en", descending: true));
        Assert.Null((string?)(await ItemAsync(new HashSet<string> { sharedIds[0] }))["title"]);
        Assert.Empty(await FindAsync("Alta"));

        // A changeset: its own draft document with the null/blank title must not fall back to the published one.
        var changed = new HashSet<string>
        {
            await CreateAsync("Delta"), await CreateAsync("Echo"), await CreateAsync("Foxtrot"),
        };
        var changedIds = changed.ToArray();
        var changeset = await Cs.CreateAsync(host, "Cleared titles");
        (await Cs.PatchAsync(host, changedIds[0], changeset, Clear(field), "en")).Expect(HttpStatusCode.OK);
        Assert.Equal([changedIds[1], changedIds[2], changedIds[0]], await OrderAsync(changed, $"&changeset={changeset}", descending: false));
        Assert.Equal([changedIds[1], changedIds[2], changedIds[0]], await OrderAsync(changed, $"&changeset={changeset}&locale=en", descending: false));
        Assert.Equal([changedIds[2], changedIds[1], changedIds[0]], await OrderAsync(changed, $"&changeset={changeset}", descending: true));
        Assert.Equal([changedIds[2], changedIds[1], changedIds[0]], await OrderAsync(changed, $"&changeset={changeset}&locale=en", descending: true));
        Assert.Null((string?)(await ItemAsync(new HashSet<string> { changedIds[0] }, changeset))["title"]);
        Assert.Empty(await FindAsync("Delta", changeset));

        // The same source drives q in the changeset's view: the untouched published title still matches, the cleared
        // changeset title does not.
        Assert.Contains(sharedIds[0], await FindAsync("Alta", changeset));
    }

    [Fact]
    public async Task A_chosen_locale_keeps_a_type_without_variants_on_its_default_locale_key_in_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var aasen = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("aasen", "Aasen", site: "docs", parent: root));
        var zeta = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("zeta", "Zeta", site: "docs", parent: root));
        var changeset = await Cs.CreateAsync(host, "Tagline");
        (await Cs.PatchAsync(host, aasen, changeset, new JsonObject { ["tagline"] = "Changed" })).Expect(HttpStatusCode.OK);
        var ids = new HashSet<string> { aasen, zeta };
        async Task<string[]> OrderAsync(string suffix, bool descending)
        {
            var items = (await host.Authoring.GetJson($"entries?type=landingPage&site=docs&sort={(descending ? "-" : "")}title{suffix}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }

        // Aasen (en "aa" is before Zeta's z; in nb "aa" is å, after z). Both the edited changeset entry and the untouched
        // published entry use the site's default-locale key (en), in the changeset's view and without one.
        Assert.Equal([aasen, zeta], await OrderAsync($"&changeset={changeset}&locale=nb", descending: false));
        Assert.Equal([zeta, aasen], await OrderAsync($"&changeset={changeset}&locale=nb", descending: true));
        Assert.Equal([aasen, zeta], await OrderAsync($"&changeset={changeset}", descending: false));
        Assert.Equal([aasen, zeta], await OrderAsync("&locale=nb", descending: false));
    }

    [Fact]
    public async Task A_changeset_that_drafts_one_locale_isnt_found_by_the_shared_drafts_title_in_another()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // Never published: a changeset's view reads its shared draft until the changeset holds a draft of its own.
        var id = await Entries.CreateAsync(host, Entries.Article("written", "Quagga", author, parent: root, locale: "nb"));
        var changeset = await Cs.CreateAsync(host, "In English");
        async Task<string[]> FindAsync(string q, string layer = "") =>
            [.. (await host.Authoring.GetJson($"entries?type=article&q={q}{layer}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];

        Assert.Equal([id], await FindAsync("quagga", $"&changeset={changeset}"));
        (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["heading"] = "Okapi" }, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal([id], await FindAsync("okapi", $"&changeset={changeset}"));
        Assert.Empty(await FindAsync("quagga", $"&changeset={changeset}"));
        Assert.Equal([id], await FindAsync("quagga"));
    }

    [Fact]
    public async Task An_unprojected_nb_variant_uses_its_nb_key()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var changeset = await Cs.CreateAsync(host, "Nb variants");
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var title = new[] { "aa", "å", "z" }[i];
            var id = await Entries.CreateAsync(host, Entries.Article($"nb-{i}", title, author, parent: root, locale: "nb"));
            (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["heading"] = title }, "nb")).Expect(HttpStatusCode.OK);
            ids.Add(id);
            titles[id] = title;
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", Guid.Parse(changeset)));

        static string Key(string title, string locale) => DocumentSortKeys.TitleKey(title, locale) ?? "";
        string[] Expected(bool descending)
        {
            var ordered = ids.Select(id => (Id: id, Key: Key(titles[id], "nb"))).ToList();
            ordered.Sort((a, b) =>
            {
                var byKey = string.CompareOrdinal(a.Key, b.Key);
                if (descending)
                {
                    byKey = -byKey;
                }
                return byKey != 0 ? byKey : (descending ? -1 : 1) * string.CompareOrdinal(a.Id, b.Id);
            });
            return [.. ordered.Select(x => x.Id)];
        }
        async Task<string[]> OrderAsync(bool descending)
        {
            var items = (await host.Authoring.GetJson($"entries?type=article&changeset={changeset}&locale=nb&sort={(descending ? "-" : "")}title&limit=50"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }
        Assert.Equal(Expected(false), await OrderAsync(false));
        Assert.Equal(Expected(true), await OrderAsync(true));
    }
}
