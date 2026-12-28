using System.Net;
using System.Text.Json.Nodes;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// What changed in a changeset since its last review (docs/spec/03-content-model.md#changeset-lifecycle): <c>changesets.diff</c>'s <c>since</c>, after a
/// rejection and an approval, and that nothing a reviewer isn't known to have read is said to be as they read it.
/// </summary>
public sealed class SinceReviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonNode> DiffAsync(AroniaTestHost host, string changeset, string query = "") =>
        (await host.Authoring.GetJson($"changesets/{changeset}/diff{query}")).Expect(HttpStatusCode.OK).Json;

    private static async Task<(string Changeset, string Ada, string Grace)> InReviewAsync(AroniaTestHost host)
    {
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Two authors" })).Expect(HttpStatusCode.Created).Json["id"]!;
        async Task<string> AuthorAsync(string name) => (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["locale"] = "en", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = name, ["bio"] = $"{name} writes." },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var (ada, grace) = (await AuthorAsync("Ada"), await AuthorAsync("Grace"));
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        return (changeset, ada, grace);
    }

    private static async Task EditAsync(AroniaTestHost host, string changeset, string entry, JsonObject set, string locale = "en")
    {
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["locale"] = locale, ["changeset"] = changeset, ["set"] = set })).Expect(HttpStatusCode.OK);
    }

    private static async Task RejectAsync(AroniaTestHost host, string changeset, string? hash) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/reject", hash is null
            ? new JsonObject { ["comment"] = "One sentence" }
            : new JsonObject { ["comment"] = "One sentence", ["contentHash"] = hash })).Expect(HttpStatusCode.OK);

    private static JsonNode Since(JsonNode diff, string entry) => diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == entry)!["since"]!;

    private static string[] Changed(JsonNode since) => [.. since["parts"]!.AsArray().SelectMany(p => p!["changes"]!.AsArray()).Select(c => (string)c!["path"]!)];

    [Fact]
    public async Task After_it_was_sent_back_the_diff_says_what_changed_since()
    {
        await using var host = await Hosts.StartAsync();
        var (changeset, ada, grace) = await InReviewAsync(host);
        var first = await DiffAsync(host, changeset);
        Assert.Null(first["since"]);
        Assert.All(first["entries"]!.AsArray(), e => Assert.Null(e!["since"]));

        var hash = (string)first["contentHash"]!;
        await RejectAsync(host, changeset, hash);
        var back = await DiffAsync(host, changeset);
        Assert.Equal("rejected", (string?)back["since"]!["kind"]);
        Assert.Equal(hash, (string?)back["since"]!["contentHash"]);
        Assert.Equal(hash, (string?)back["contentHash"]);
        Assert.Empty(Changed(Since(back, ada)));

        // One field of one, from what the reviewer read (not from nothing) to the draft now.
        await EditAsync(host, changeset, ada, new JsonObject { ["bio"] = "Ada wrote." });
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var again = await DiffAsync(host, changeset);
        var part = Assert.Single(Since(again, ada)["parts"]!.AsArray())!;
        Assert.Equal("en", (string?)part["locale"]);
        Assert.True((bool)part["read"]!);
        var change = Assert.Single(part["changes"]!.AsArray())!;
        Assert.Equal(("Ada writes.", "Ada wrote."), ((string?)change["before"], (string?)change["after"]));
        Assert.True((bool)Since(again, grace)["read"]!);
        Assert.Empty(Since(again, grace)["parts"]!.AsArray());
        Assert.False((bool)Since(again, grace)["around"]!);

        // An entry and a language added since are new whole; an entry taken out is named on the first page.
        var added = (string)(await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = "Edith" } }))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        await EditAsync(host, changeset, ada, new JsonObject { ["bio"] = "Ada skrev." }, "nb");
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{grace}/remove")).Expect(HttpStatusCode.OK);
        var last = await DiffAsync(host, changeset);
        Assert.False((bool)Since(last, added)["read"]!);
        Assert.False((bool)Since(last, ada)["parts"]!.AsArray().Single(p => (string?)p!["locale"] == "nb")!["read"]!);
        Assert.Equal(grace, (string?)Assert.Single(last["since"]!["removed"]!.AsArray())!["entry"]);
        var paged = await DiffAsync(host, changeset, "?limit=1");
        Assert.Single(paged["since"]!["removed"]!.AsArray());
        Assert.Empty((await DiffAsync(host, changeset, $"?limit=1&cursor={paged["next"]}"))["since"]!["removed"]!.AsArray());
    }

    [Fact]
    public async Task What_the_reviewer_had_not_read_is_never_said_to_be_read()
    {
        await using var host = await Hosts.StartAsync();
        var (changeset, ada, _) = await InReviewAsync(host);
        var read = (string)(await DiffAsync(host, changeset))["contentHash"]!;

        // It changed while the reviewer had it open: sent back all the same, and nothing is known to have been read.
        await EditAsync(host, changeset, ada, new JsonObject { ["bio"] = "Written meanwhile." });
        await RejectAsync(host, changeset, read);
        Assert.Null((await DiffAsync(host, changeset))["since"]);
        // Nor where they don't say what they read.
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await RejectAsync(host, changeset, null);
        Assert.Null((await DiffAsync(host, changeset))["since"]);

        // An edit made in review is in what a decision about it read, though no request kept it.
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await EditAsync(host, changeset, ada, new JsonObject { ["bio"] = "Edited in review." });
        var hash = (string)(await DiffAsync(host, changeset))["contentHash"]!;
        await RejectAsync(host, changeset, hash);
        await EditAsync(host, changeset, ada, new JsonObject { ["bio"] = "After." });
        var change = Assert.Single(Since(await DiffAsync(host, changeset), ada)["parts"]![0]!["changes"]!.AsArray())!;
        Assert.Equal("Edited in review.", (string?)change["before"]);

        // A later decision about something unread leaves the earlier record as what is known.
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await RejectAsync(host, changeset, hash);
        Assert.Equal(hash, (string?)(await DiffAsync(host, changeset))["since"]!["contentHash"]);

        // The retention removed what they read: all of it is new again.
        host.Clock.Advance(TimeSpan.FromDays(91));
        (await host.Authoring.PostJson($"entries/{ada}/checkpoints", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("jobs/versions.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.False((bool)Since(await DiffAsync(host, changeset), ada)["read"]!);
    }

    [Fact]
    public async Task What_is_published_or_recorded_around_the_drafts_since_shows_and_so_does_a_change_taken_back()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Home" })).Expect(HttpStatusCode.Created).Json["id"]!;
        async Task WriteAsync(string field, string? value, string? layer) => (await host.Authoring.PatchJson($"entries/{page}",
            layer is null ? new JsonObject { ["set"] = new JsonObject { [field] = value } } : new JsonObject { ["changeset"] = layer, ["set"] = new JsonObject { [field] = value } })).Expect(HttpStatusCode.OK);
        await WriteAsync("summary", "New summary", changeset);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await RejectAsync(host, changeset, (string)(await DiffAsync(host, changeset))["contentHash"]!);

        // Taken back: the diff against what is published no longer has it, and what changed since does.
        await WriteAsync("summary", null, changeset);
        await WriteAsync("heading", "Welcome", changeset);
        Assert.Equal(["heading", "summary"], Changed(Since(await DiffAsync(host, changeset), page)).Order(StringComparer.Ordinal));
        Assert.False((bool)Since(await DiffAsync(host, changeset), page)["around"]!);

        // The page is published again beside it.
        await WriteAsync("summary", "Published meanwhile", null);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.True((bool)Since(await DiffAsync(host, changeset), page)["around"]!);
    }

    [Fact]
    public async Task An_approval_an_edit_dropped_is_what_the_next_review_is_compared_with()
    {
        await using var host = await Hosts.StartAsync();
        var (changeset, ada, grace) = await InReviewAsync(host);
        var hash = (string)(await DiffAsync(host, changeset))["contentHash"]!;
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(await SteppedUpAsync(host)), Ct);
        // The request's checkpoints hold what was approved: none is made again.
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE reason = 'review'"));

        await EditAsync(host, changeset, ada, new JsonObject { ["name"] = "Ada L" });
        var diff = await DiffAsync(host, changeset);
        Assert.Equal("approved", (string?)diff["since"]!["kind"]);
        Assert.Equal(["name"], Changed(Since(diff, ada)));
        Assert.Empty(Changed(Since(diff, grace)));
    }

    [Fact]
    public async Task Deciding_and_publishing_an_entry_of_it_at_once_never_deadlock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has one writer at a time.");
        await using var host = await Hosts.StartAsync();
        var (changeset, ada, grace) = await InReviewAsync(host);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Again" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var person = new ExecutionOptions(await SteppedUpAsync(host));
        var deadlocks = await Database.ScalarAsync(host, "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()");
        var decided = 0;
        for (var round = 0; round < 40; round++)
        {
            foreach (var entry in new[] { ada, grace })
            {
                // The clock stands still: the approver's step-up lasts ten minutes.
                foreach (var body in new JsonObject[]
                {
                    new() { ["changeset"] = changeset, ["set"] = new JsonObject { ["bio"] = $"In the changeset {round}" } },
                    new() { ["target"] = "shared", ["set"] = new JsonObject { ["name"] = $"{(entry == ada ? "Ada" : "Grace")} {round}" } },
                })
                {
                    body["locale"] = "en";
                    (await host.Authoring.PatchJson($"entries/{entry}", body)).Expect(HttpStatusCode.OK);
                }
            }
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
            var hash = (string)(await DiffAsync(host, changeset))["contentHash"]!;
            async Task<bool> ApproveAsync()
            {
                try
                {
                    await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, person, Ct);
                    return true;
                }
                catch (Aronia.Problems.ProblemException ex) when (ex.Problem.Reason is "contentChanged" or "fieldConflict")
                {
                    // The publish came first: what they read is no longer what it is.
                    return false;
                }
            }
            // Approved already in every other round, so the publish drops an approval and takes the changeset's row.
            if (round % 2 == 1)
            {
                Assert.True(await ApproveAsync());
            }
            var decision = round % 4 < 2 ? ApproveAsync() : Task.Run(async () =>
            {
                await RejectAsync(host, changeset, hash);
                return true;
            });
            var publishes = new[] { ada, grace }.Select(entry => host.Authoring.PostJson($"entries/{entry}/publish")).ToList();
            decided += await decision ? 1 : 0;
            foreach (var publish in publishes)
            {
                (await publish).Expect(HttpStatusCode.OK);
            }
            await host.Authoring.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Next round" });
        }
        Assert.InRange(decided, 20, 40);
        Assert.Equal(deadlocks, await Database.ScalarAsync(host, "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()"));
    }

    private static async Task<Actor> SteppedUpAsync(AroniaTestHost host)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, $3, 'passkey')
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return Actor.LocalDeveloper("aronia-admin") with { SessionId = session };
    }
}
