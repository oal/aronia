using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Jobs;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>The G-A verification's findings (docs/spec/03-content-model.md#history, 05 retention): prune races, kept checkpoints.</summary>
public sealed class GapFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonArray> HistoryAsync(Aronia.Testing.AroniaTestHost host, string id, string query = "") =>
        (await host.Authoring.GetJson($"entries/{id}/versions{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

    private static async Task<int> PruneAsync(Aronia.Testing.AroniaTestHost host)
    {
        var run = (await host.Authoring.PostJson("jobs/versions.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        return (int)(await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["checkpoints"]!;
    }

    private static async Task<string> SaveAsync(Aronia.Testing.AroniaTestHost host, string id, string? changeset = null) =>
        (string)(await host.Authoring.PostJson($"entries/{id}/checkpoints", changeset is null ? null : new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.Created).Json["versions"]![0]!["id"]!;

    [Fact]
    public async Task A_publish_that_commits_after_the_prune_read_its_candidates_keeps_its_parent()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "About two writers at once, and SQLite has one (StoreTests.Pruning_keeps_the_checkpoint_a_publish_names_and_a_parts_newest).");
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "One" } })).Expect(HttpStatusCode.OK);
        var parent = Guid.Parse(await SaveAsync(host, id));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Two" } })).Expect(HttpStatusCode.OK);
        await SaveAsync(host, id);
        host.Clock.Advance(TimeSpan.FromDays(91));

        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var prune = await storage.BeginAsync(Ct))
        {
            // The prune has read and locked its candidates: the older save is one (not a parent yet, not the newest).
            var candidates = await prune.Content.LockPrunableCheckpointsAsync(host.Clock.GetUtcNow() - TimeSpan.FromDays(90), 500, Ct);
            Assert.Contains(parent, candidates);

            await using var other = new NpgsqlConnection(host.ConnectionString);
            await other.OpenAsync(Ct);
            // While the prune holds its lock, a publish naming the checkpoint (GetLatestCheckpointAsync: FOR KEY SHARE) waits.
            await using (var transaction = await other.BeginTransactionAsync(Ct))
            {
                await using var share = new NpgsqlCommand("SELECT id FROM aronia.versions WHERE id = $1 FOR KEY SHARE NOWAIT", other, transaction) { Parameters = { new() { Value = parent } } };
                var refused = await Assert.ThrowsAsync<PostgresException>(() => share.ExecuteScalarAsync(Ct));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, refused.SqlState);
            }
            // A publish that took its share lock before the prune locked, and committed after the prune read its candidates,
            // has named the checkpoint as a parent by the time the prune deletes.
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO aronia.versions (id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at)
                SELECT gen_random_uuid(), entry_id, locale, 99, 'published', data, parent_id, schema_hash, ARRAY[id], NULL, actor, created_at FROM aronia.versions WHERE id = $1
                """, other) { Parameters = { new() { Value = parent } } })
            {
                await insert.ExecuteNonQueryAsync(Ct);
            }

            var deleted = await prune.Content.DeleteCheckpointsAsync(candidates, Ct);
            Assert.Equal(0, deleted);
            await prune.CommitAsync(Ct);
        }
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE id = $1", parent));
    }

    [Fact]
    public async Task A_shared_draft_rebased_onto_a_changesets_publish_names_its_earlier_save_as_a_parent()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Shared" } })).Expect(HttpStatusCode.OK);
        var save = await SaveAsync(host, id);

        // A changeset publishes another field (#3); the shared draft is rebased onto it.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Heading" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "New home" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        // A checkpoint of the rebased draft names the earlier save and the publish it was rebased onto.
        var later = (await host.Authoring.PostJson($"entries/{id}/checkpoints")).Expect(HttpStatusCode.Created).Json["versions"]![0]!;
        var third = (await HistoryAsync(host, id, "?kind=published"))[0]!;
        Assert.Equal(3, (int)third["number"]!);
        Assert.Equal([save, (string)third["id"]!], JsonAssert.Strings(later["parents"]));

        // The shared draft's publish names its last checkpoint; the earlier save stays reachable through it.
        var published = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(5, (int)published["published"]!["number"]!);
        var fifth = (await HistoryAsync(host, id, "?kind=published"))[0]!;
        Assert.Contains((string)later["id"]!, JsonAssert.Strings(fifth["parents"]));
    }

    [Fact]
    public async Task A_save_made_before_another_layer_published_is_still_the_parent_of_the_layers_publish()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Shared" } })).Expect(HttpStatusCode.OK);
        var save = await SaveAsync(host, id);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Heading" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "New home" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        // #2 (the save) is below #3 (the changeset's publish), but the shared draft hasn't published since it was made.
        var published = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (int)published["published"]!["number"]!);
        var fourth = (await HistoryAsync(host, id, "?kind=published"))[0]!;
        Assert.Contains(save, JsonAssert.Strings(fourth["parents"]));

        host.Clock.Advance(TimeSpan.FromDays(91));
        Assert.Equal(0, await PruneAsync(host));
        (await host.Authoring.GetJson($"entries/{id}/versions/{save}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_layers_newest_checkpoint_is_kept_while_the_layer_has_a_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Shared" } })).Expect(HttpStatusCode.OK);
        var shared = await SaveAsync(host, id);
        // A changeset's save is the part's newest version (#3), so the shared save isn't.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Heading" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "New home" } })).Expect(HttpStatusCode.OK);
        await SaveAsync(host, id, changeset);

        host.Clock.Advance(TimeSpan.FromDays(91));
        Assert.Equal(0, await PruneAsync(host));
        (await host.Authoring.GetJson($"entries/{id}/versions/{shared}")).Expect(HttpStatusCode.OK);

        // A newer save in the same layer takes over: the older one is just old history.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Shared again" } })).Expect(HttpStatusCode.OK);
        await SaveAsync(host, id);
        Assert.Equal(1, await PruneAsync(host));
        (await host.Authoring.GetJson($"entries/{id}/versions/{shared}")).Problem(HttpStatusCode.NotFound, "not_found", "version");
    }
}
