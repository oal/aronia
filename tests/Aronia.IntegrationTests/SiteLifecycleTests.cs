using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.IntegrationTests.Reading;
using Aronia.Search;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Sites coming and going (docs/spec/04-schema.md#schema-migrations).</summary>
public sealed class SiteLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task IndexAsync(AroniaTestHost host)
    {
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
    }

    /// <summary>
    /// A site whose locale no site had: shared entries without variants are live in every locale of every site, so a
    /// published one gets its documents there (by id, in listings, as a draft for entries.search), as when a site gains a
    /// locale. The reading model's companies are such entries; the database pretends to have applied a model with only the
    /// annex site (en).
    /// </summary>
    [Fact]
    public async Task A_new_site_with_a_new_locale_gives_shared_entries_without_variants_their_documents_there()
    {
        await using var host = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>().AddSite<AnnexSite>());
        var company = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "company", ["fields"] = new JsonObject { ["name"] = "Acme" } });
        (await host.Authoring.PatchJson($"entries/{company}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Acme Corp" } })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        // As an install that had only English stored it: nothing in nb.
        foreach (var table in new[] { "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys" })
        {
            await Database.ExecuteAsync(host, $"DELETE FROM aronia.{table} WHERE locale = 'nb'");
        }
        var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
        var sites = manifest["sites"]!.AsArray();
        foreach (var site in sites.Where(s => (string?)s!["id"] != "annex").ToList())
        {
            sites.Remove(site);
        }
        manifest["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var added = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "addSite" && (string?)s["site"] == "main")!;
        Assert.Contains(added["actions"]!.AsArray(), a => (string?)a!["kind"] == "rebuildDocuments" && (string?)a["type"] == "company");
        // A type with variants gets its documents per variant, from its own parts.
        Assert.DoesNotContain(added["actions"]!.AsArray(), a => (string?)a!["type"] == "person");
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Expect(HttpStatusCode.OK);

        var read = (await host.Query.GetJson($"entries/{company}?site=main&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Acme", (string?)read["fields"]!["name"]);
        var listed = (await host.Query.GetJson("entries?site=main&type=company&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(listed["items"]!.AsArray(), i => (string?)i!["id"] == company);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND locale = 'nb'", Guid.Parse(company)));
        await IndexAsync(host);
        var found = (await host.Authoring.GetJson("entries/search?q=Corp&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(found["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == company && (string?)i["matchedLocale"] == "nb");
    }
}
