using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>The verifier's M11-B findings on the core side.</summary>
public sealed partial class AdminReadsTests
{
    [Fact]
    public async Task Changeset_views_name_their_owner_and_authors_and_an_agents_changeset_has_no_title_but_its_owner()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        using var editor = await ClientAsync(host, Editor, "content:read", "content:write");
        var view = (string)(await editor.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await editor.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" }, ["changeset"] = view })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], view, new JsonObject { ["tagline"] = "Also" })).Expect(HttpStatusCode.OK);

        var read = await Cs.GetAsync(host, view);
        Assert.Equal(Editor, (string?)read["owner"]!["name"]);
        var authors = read["review"]!["authors"]!.AsArray();
        Assert.Equal([Editor, "Local developer"], authors.Select(a => (string?)a!["name"]));
        var listed = (await host.Authoring.GetJson("changesets?limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(c => (string?)c!["id"] == view)!;
        Assert.Equal(Editor, (string?)listed["owner"]!["name"]);

        // An agent's changeset: no title (surfaces name it from its owner and client), the owner with the client.
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        var written = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Agent's" } })).Expect(HttpStatusCode.OK).Json;
        var agentChangeset = written["target"]!["changeset"]!;
        Assert.Equal("", (string?)agentChangeset["title"]);
        Assert.Equal("agent", (string?)agentChangeset["kind"]);
        var agentView = await Cs.GetAsync(host, (string)agentChangeset["id"]!);
        Assert.Equal("", (string?)agentView["title"]);
        Assert.Equal("Claude", (string?)agentView["owner"]!["client"]);
        Assert.Equal("Local developer", (string?)agentView["owner"]!["name"]);
        // Problems name it in English from its owner.
        (await host.Authoring.PostConfirmed($"changesets/{agentChangeset["id"]}/abandon")).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "x" }, ["changeset"] = agentChangeset["id"]!.DeepClone() }))
            .Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        Assert.Contains("of Claude", (string?)refused["detail"]);
    }

    [Fact]
    public async Task Changesets_list_sorts_by_publish_time_listing_only_scheduled_ones()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        var ids = new List<string>();
        foreach (var (page, hours) in new[] { (pages[0], 3), (pages[1], 1), (pages[2], 2) })
        {
            var cs = await Cs.CreateAsync(host, $"In {hours} hours");
            (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Scheduled" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours).ToString("O") })).Expect(HttpStatusCode.OK);
            ids.Add(cs);
        }
        var open = await Cs.CreateAsync(host, "Not scheduled");

        var order = new List<string?>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"changesets?sort=publishAt&limit=1{(cursor is null ? "" : "&after=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            order.AddRange(Ids(page));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal([ids[1], ids[2], ids[0]], order);
        Assert.DoesNotContain(open, order);
        // The default stays newest-changed first; an unknown sort is refused.
        Assert.Contains(open, Ids((await host.Authoring.GetJson("changesets?limit=50")).Expect(HttpStatusCode.OK).Json));
        (await host.Authoring.GetJson("changesets?sort=title")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    /// <summary>
    /// Finding 9: the find keys' site refresh (and the tree types') takes the find-keys lock exclusively, every writer's
    /// refresh at commit takes it shared, so a refresh never reads state the other is about to replace. Holding it
    /// exclusively here, a draft write waits for it.
    /// </summary>
    [Fact]
    public async Task A_writers_find_keys_refresh_waits_for_the_site_refresh_lock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A Postgres lock between writers, and SQLite has one writer.");
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({PostgresContentStore.FindKeysLockKey("aronia:aronia:")})", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        var write = Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Waits" });
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.False(write.IsCompleted, "the write's refresh didn't wait for the exclusive find-keys lock");
        await transaction.CommitAsync(Ct);
        (await write).Expect(HttpStatusCode.OK);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entry_find_keys WHERE entry_id = $1 AND shared", Guid.Parse(pages[0])) > 0);
    }
}
