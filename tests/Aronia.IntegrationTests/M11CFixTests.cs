using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Operations;
using Aronia.Postgres;
using Aronia.Search;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M11-C verifier's findings (M11-C2): an entry a changeset made is removed after the search indexer wrote its draft
/// search documents; the find keys' site and tree-type refresh takes its lock at commit, last; changeset events carry the
/// owner that names an agent's changeset; entries.duplicate leaves unique values empty.
/// </summary>
public sealed class M11CFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task IndexAsync(AroniaTestHost host) => await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);

    /// <summary>
    /// Runs the indexer until <paramref name="done"/> holds: the indexer reads the event log up to the cluster-wide
    /// consumer horizon, which other tests' open transactions can hold back for a moment.
    /// </summary>
    private static async Task IndexUntilAsync(AroniaTestHost host, Func<Task<bool>> done)
    {
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await IndexAsync(host);
            if (await done())
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "The index didn't come to hold what the test waits for.");
            await Task.Delay(100, Ct);
        }
    }

    private static Task<long> DraftSearchRowsAsync(AroniaTestHost host, string entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_search_documents WHERE entry_id = $1", Guid.Parse(entry));

    private static async Task<string> CreateInAsync(AroniaTestHost host, string changeset, string slug, string parent)
    {
        var body = Entries.LandingPage(slug, "Made in a changeset " + slug, site: "main", parent: parent);
        body["changeset"] = changeset;
        return await Entries.CreateAsync(host, body);
    }

    /// <summary>Finding 1: abandoning a changeset, or removing an entry it made, once the indexer ran (it was a 500: the foreign key).</summary>
    [Fact]
    public async Task An_entry_a_changeset_made_is_removed_after_the_search_indexer_wrote_its_draft_search_documents()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "about");

        // changesets.abandon: the entry it made, and its draft of a published page.
        var abandoned = await Cs.CreateAsync(host, "Abandoned");
        var made = await CreateInAsync(host, abandoned, "made", root);
        (await Cs.PatchAsync(host, pages[0], abandoned, new JsonObject { ["heading"] = "Edited in a changeset" })).Expect(HttpStatusCode.OK);
        await IndexUntilAsync(host, async () => await DraftSearchRowsAsync(host, made) > 0
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_search_documents WHERE layer_id = $1", Guid.Parse(abandoned)) > 1);
        Assert.True(await DraftSearchRowsAsync(host, made) > 0);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_search_documents WHERE layer_id = $1", Guid.Parse(abandoned)) > 1);
        (await host.Authoring.PostConfirmed($"changesets/{abandoned}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(made)));
        // The layer's search documents go with its drafts, before the indexer runs again.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_search_documents WHERE layer_id = $1", Guid.Parse(abandoned)));
        await IndexAsync(host);

        // changesets.removeEntry of an entry it made (what a sync's set-aside runs too).
        var removing = await Cs.CreateAsync(host, "Removing");
        var other = await CreateInAsync(host, removing, "other", root);
        await IndexUntilAsync(host, async () => await DraftSearchRowsAsync(host, other) > 0);
        Assert.True(await DraftSearchRowsAsync(host, other) > 0);
        (await host.Authoring.PostJson($"changesets/{removing}/entries/{other}/remove")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await DraftSearchRowsAsync(host, other));
        await IndexAsync(host);
        var hits = (await host.Authoring.GetJson($"entries/search?q=changeset&changeset={removing}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(hits, h => (string?)h!["entry"]!["id"] == other);

        // A row the indexer writes while the entry is being removed goes with it (the foreign key's cascade).
        Assert.Equal("c", await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT confdeltype::text FROM pg_constraint WHERE conname = 'draft_search_documents_entry_id_fkey' AND connamespace = 'aronia'::regnamespace",
            "SELECT CASE on_delete WHEN 'CASCADE' THEN 'c' ELSE on_delete END FROM pragma_foreign_key_list('draft_search_documents') WHERE \"table\" = 'entries'")));
    }

    /// <summary>
    /// Finding 3: a schema apply's refresh of a site's entries (and a tree type's) waits until commit for the find-keys
    /// lock, the last lock it takes; before that it holds no find-keys lock, so a writer's refresh doesn't wait behind it
    /// while it may still take changeset and row locks.
    /// </summary>
    [Fact]
    public async Task The_site_refresh_of_the_find_keys_takes_its_lock_exclusively_at_commit()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A Postgres lock between writers, and SQLite has one writer.");
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var key = PostgresContentStore.FindKeysLockKey("aronia:aronia:");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.entry_find_keys WHERE entry_id = $1", Guid.Parse(pages[1]));

        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var sites = new List<SiteRow>();
            await using (var connection = await TestDb.OpenAsync(host))
            {
                await using var command = connection.Command("SELECT id, config_hash, default_locale, ordinal FROM aronia.sites WHERE ordinal IS NOT NULL ORDER BY ordinal");
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    var id = reader.GetString(0);
                    sites.Add(new SiteRow(id, reader.GetString(1), host.Clock.GetUtcNow())
                    {
                        DefaultLocale = id == "main" ? "nb" : reader.GetString(2),
                        Ordinal = reader.GetInt32(3),
                    });
                }
            }
            await session.Schema.UpsertSitesAsync(sites, Ct);
            await session.Schema.SyncTreeTypesAsync(["landingPage"], Ct);

            // Not held yet: another transaction takes it exclusively at once, and a writer commits beside this one.
            Assert.Equal("true", await Database.ScalarTextAsync(host, $"SELECT pg_try_advisory_xact_lock({key})::text"));
            (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Not waiting" })).Expect(HttpStatusCode.OK);

            await session.CommitAsync(Ct);
        }
        // The commit re-keyed every entry of the site, the one whose keys were removed among them.
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entry_find_keys WHERE entry_id = $1", Guid.Parse(pages[1])) > 0);
    }

    /// <summary>Finding 5: an agent's changeset has no title, so its events carry the owner and client that name it.</summary>
    [Fact]
    public async Task Changeset_events_carry_the_owner_and_kind_that_name_an_agents_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Claude Code", ["client"] = "Claude Code", ["agent"] = true }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        using var agent = host.CreateAuthoringClient(token);
        var written = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "From an agent" } })).Expect(HttpStatusCode.OK).Json;
        var changeset = (string)written["target"]!["changeset"]!["id"]!;
        Assert.Equal("", (string?)written["target"]!["changeset"]!["title"]);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        foreach (var type in new[] { "changeset.created", "changeset.reviewRequested", "changeset.published" })
        {
            var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
                "SELECT payload::text FROM aronia.events WHERE type = $1 AND changeset_id = $2", type, Guid.Parse(changeset)))!)!;
            Assert.Equal("", (string?)payload["title"]);
            Assert.Equal("agent", (string?)payload["kind"]);
            Assert.Equal("user", (string?)payload["owner"]!["kind"]);
            Assert.Equal(Actor.LocalDeveloperId, (string?)payload["owner"]!["id"]);
            Assert.Equal("Claude Code", (string?)payload["owner"]!["client"]);
        }
        // Log lines name it in English from the stored row.
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var row = await session.Content.GetChangesetAsync(Guid.Parse(changeset), Ct);
        Assert.Equal($"Claude Code's changes for {Actor.LocalDeveloperId}", Aronia.Operations.Changesets.ChangesetNames.English(row!));
        await session.RollbackAsync(Ct);
    }

    /// <summary>
    /// Finding 7: a copy can't share a [Unique] value, so entries.duplicate leaves those empty and says so. A retired field
    /// (read-only) isn't copied either: writing it to a new entry was refused, so a type with one couldn't be duplicated.
    /// </summary>
    [Fact]
    public async Task Entries_duplicate_leaves_unique_values_empty_and_names_them()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", bio: "Writes about gardens."));
        var copy = (await host.Authoring.PostJson($"entries/{author}/duplicate")).Expect(HttpStatusCode.Created).Json;
        var fields = copy["entry"]!["fields"]!;
        Assert.Null((string?)fields["name"]);
        Assert.Equal("Writes about gardens.", (string?)fields["bio"]);
        var warning = copy["warnings"]!.AsArray().Single(w => (string?)w!["code"] == "uniqueCleared")!;
        Assert.Equal("/fields/name", (string?)warning["path"]);

        // With a name of its own it publishes; with the original's it would be refused.
        var id = (string)copy["entry"]!["id"]!;
        (await Cs.PatchAsync(host, id, null, new JsonObject { ["name"] = "Kari" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notUnique");
        (await Cs.PatchAsync(host, id, null, new JsonObject { ["name"] = "Kari Nordmann" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // A page keeps its slug rule and gets no warning.
        var (_, pages) = await Cs.PagesAsync(host, "about");
        var page = (await host.Authoring.PostJson($"entries/{pages[0]}/duplicate")).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("about-copy", (string?)page["entry"]!["fields"]!["slug"]);
        Assert.DoesNotContain(page["warnings"]!.AsArray(), w => (string?)w!["code"] == "uniqueCleared");
    }
}
