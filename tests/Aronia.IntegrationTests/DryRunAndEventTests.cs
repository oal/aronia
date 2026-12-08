using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Entries;

namespace Aronia.IntegrationTests;

/// <summary>Events commit in the operation's transaction; a dry run is the real run, rolled back.</summary>
public sealed class DryRunAndEventTests
{
    [Fact]
    public async Task Writes_append_events_with_the_actor()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "x" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        var entryId = Guid.Parse(id);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.created' AND retention = 'audit'", entryId));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND retention = 'draft'", entryId));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.published' AND $2 = ANY(cache_tags)", entryId, $"e:{id}"));
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND actor->>'id' = 'local-developer'", entryId));
        // The create's two events were written by one transaction.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(DISTINCT tx_id) FROM aronia.events WHERE entry_id = $1 AND (type = 'entry.created' OR (type = 'entry.draftSaved' AND payload->>'revision' = '1'))", entryId));
    }

    [Fact]
    public async Task A_dry_run_patch_returns_the_real_result_and_changes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events");

        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Maybe" } })).Expect(HttpStatusCode.OK);

        Assert.True((bool)dry.Json["dryRun"]!);
        Assert.Equal("true", dry.Header("Aronia-Dry-Run"));
        Assert.Equal("Maybe", (string?)dry.Json["entry"]!["fields"]!["summary"]);
        Assert.Equal(2, (long)dry.Json["entry"]!["sys"]!["revision"]!);
        var entry = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        Assert.Null(entry.Json["fields"]!["summary"]);
        Assert.Equal(1, (long)entry.Json["sys"]!["revision"]!);
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"));
    }

    [Fact]
    public async Task A_dry_run_publish_validates_and_projects_but_publishes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        var dry = (await host.Authoring.PostJson($"entries/{id}/publish", configure: r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        Assert.True((bool)dry.Json["dryRun"]!);
        Assert.Equal("/", (string?)dry.Json["published"]!["routes"]![0]!["path"]);

        (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.NotFound);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions"));

        var missing = await Entries.CreateAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main" });
        (await host.Authoring.PostJson($"entries/{missing}/publish?dryRun")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
    }

    [Fact]
    public async Task The_executor_runs_operations_without_http()
    {
        await using var host = await Hosts.StartAsync();
        var created = await host.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Kari" } });
        var published = await host.PublishAsync(created.Entry.Id);

        Assert.Null(published.Entry.Sys.Site);
        Assert.Equal("Kari", published.Entry.Sys.Title);
        Assert.Equal(host.Clock.GetUtcNow(), published.Entry.Sys.PublishedAt);
        // A shared entry is projected once per locale where it is live, with no site. Authors have a localized field,
        // and only the default locale's variant was written.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND site_id IS NULL AND locale = 'en'", created.Entry.Id));
    }

    [Fact]
    public async Task Timestamps_come_from_the_injected_clock()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        host.Clock.Advance(TimeSpan.FromHours(2));
        var published = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal("2027-03-01T09:00:00Z", (string?)published.Json["entry"]!["sys"]!["createdAt"]);
        Assert.Equal("2027-03-01T11:00:00Z", (string?)published.Json["entry"]!["sys"]!["publishedAt"]);
    }
}
