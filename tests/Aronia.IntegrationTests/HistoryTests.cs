using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Jobs;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Draft checkpoints and history (docs/spec/03-content-model.md#history): saves, autosave buckets, publish parents, retention, restore.</summary>
public sealed class HistoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonArray Items(Reply reply) => reply.Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

    private static async Task<JsonArray> HistoryAsync(Aronia.Testing.AroniaTestHost host, string id, string query = "") =>
        Items(await host.Authoring.GetJson($"entries/{id}/versions{query}"));

    [Fact]
    public async Task Saves_and_autosave_buckets_become_checkpoints_a_publish_keeps_its_parent_and_retention_prunes_the_rest()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // Start at the beginning of an autosave bucket (10 minutes by default).
        var bucket = TimeSpan.FromMinutes(10).Ticks;
        host.Clock.Advance(TimeSpan.FromTicks(bucket - host.Clock.GetUtcNow().UtcTicks % bucket));
        var start = host.Clock.GetUtcNow();

        // Two writes in one bucket: nothing is copied.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "One" } })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Two" } })).Expect(HttpStatusCode.OK);
        Assert.Single(await HistoryAsync(host, id));

        // The first write in a later bucket copies the draft as it stood, with its author and time.
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Three" } })).Expect(HttpStatusCode.OK);
        var history = await HistoryAsync(host, id);
        Assert.Equal(2, history.Count);
        var autosave = history[0]!;
        Assert.Equal("checkpoint", (string?)autosave["kind"]);
        Assert.Equal("autosave", (string?)autosave["reason"]);
        Assert.Equal(2, (int)autosave["number"]!);
        Assert.Null(autosave["changeset"]);
        Assert.Equal(start.AddMinutes(1), DateTimeOffset.Parse((string)autosave["createdAt"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Two", (string?)(await host.Authoring.GetJson($"entries/{id}/versions/{autosave["id"]}")).Expect(HttpStatusCode.OK).Json["fields"]!["summary"]);
        var first = history[1]!;
        Assert.Equal("published", (string?)first["kind"]);
        Assert.True((bool)first["current"]!);

        // A write in the same bucket again, then an explicit save with a note.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Four" } })).Expect(HttpStatusCode.OK);
        var saved = (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["note"] = "Before the rewrite" })).Expect(HttpStatusCode.Created);
        var save = Assert.Single(saved.Json["versions"]!.AsArray())!;
        Assert.Equal("save", (string?)save["reason"]);
        Assert.Equal("Before the rewrite", (string?)save["note"]);
        Assert.Equal(3, (int)save["number"]!);
        Assert.Equal([(string)autosave["id"]!], JsonAssert.Strings(save["parents"]));
        Assert.Equal($"/api/authoring/v1/entries/{id}/versions/{save["id"]}", saved.Response.Headers.Location?.ToString());
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.checkpointSaved"));

        // The publish names the draft's last checkpoint as a parent.
        var published = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (int)published["published"]!["number"]!);
        history = await HistoryAsync(host, id, "?kind=published");
        Assert.Equal(2, history.Count);
        Assert.Equal([(string)first["id"]!, (string)save["id"]!], JsonAssert.Strings(history[0]!["parents"]));
        Assert.Equal(2, (await HistoryAsync(host, id, "?kind=checkpoint")).Count);

        // Paging: one at a time, newest first.
        var page = (await host.Authoring.GetJson($"entries/{id}/versions?limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (int)page["items"]![0]!["number"]!);
        page = (await host.Authoring.GetJson($"entries/{id}/versions?limit=1&cursor={page["next"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, (int)page["items"]![0]!["number"]!);

        // Past the retention period, versions.prune removes the autosave but keeps the save a published version names.
        host.Clock.Advance(TimeSpan.FromDays(91));
        (await host.Authoring.PostJson("jobs/versions.prune/run")).Problem(HttpStatusCode.Forbidden, "refused", "destructiveNotAllowed");
        var run = (await host.Authoring.PostJson("jobs/versions.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var finished = (await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)finished["state"]);
        Assert.Equal(1, (int)finished["result"]!["checkpoints"]!);
        Assert.Equal(new[] { 4, 3, 1 }, await NumbersAsync(host, id));
        (await host.Authoring.GetJson($"entries/{id}/versions/{autosave["id"]}")).Problem(HttpStatusCode.NotFound, "not_found", "version");
    }

    [Fact]
    public async Task Autosave_keeps_a_later_state_that_matches_an_older_checkpoint()
    {
        const string Ola = "ola@example.com";
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:editor:0"] = "content.read",
            ["Aronia:Access:Roles:editor:1"] = "content.write",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
        });
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, "Ola", ["content:read", "content:write"], Ct));
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var start = host.Clock.GetUtcNow();
        (await ola.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "A" } })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        var kariTime = host.Clock.GetUtcNow();
        (await kari.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "B" } })).Expect(HttpStatusCode.OK);
        (await kari.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "A" } })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        (await ola.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "C" } })).Expect(HttpStatusCode.OK);

        var checkpoints = await HistoryAsync(host, id, "?kind=checkpoint");
        // The oldest is the draft as it was made, by neither of them.
        Assert.Equal(3, checkpoints.Count);
        var kariState = checkpoints[0]!;
        Assert.Equal("A", (string?)(await host.Authoring.GetJson($"entries/{id}/versions/{kariState["id"]}")).Expect(HttpStatusCode.OK).Json["fields"]!["summary"]);
        Assert.Equal(Kari, (string?)kariState["actor"]!["id"]);
        Assert.Equal(kariTime, DateTimeOffset.Parse((string)kariState["createdAt"]!, System.Globalization.CultureInfo.InvariantCulture));
        var older = checkpoints[1]!;
        Assert.Equal(Ola, (string?)older["actor"]!["id"]);
        Assert.Equal(start, DateTimeOffset.Parse((string)older["createdAt"]!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_draft_someone_else_writes_over_is_kept_in_its_writers_name_whatever_the_interval()
    {
        const string Ola = "ola@example.com";
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:editor:0"] = "content.read",
            ["Aronia:Access:Roles:editor:1"] = "content.write",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
        });
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, "Ola", ["content:read", "content:write"], Ct));
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        static JsonObject Summary(string text) => new() { ["set"] = new JsonObject { ["summary"] = text } };
        (await kari.PatchJson($"entries/{id}", Summary("Kari's"))).Expect(HttpStatusCode.OK);
        // Another field first: Kari's text is still in the draft then, and Ola is its last writer when it goes.
        (await ola.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Ola's home" } })).Expect(HttpStatusCode.OK);
        (await ola.PatchJson($"entries/{id}", Summary("Ola's"))).Expect(HttpStatusCode.OK);
        (await ola.PatchJson($"entries/{id}", Summary("Ola's, again"))).Expect(HttpStatusCode.OK);

        var kept = Assert.Single(await HistoryAsync(host, id, "?kind=checkpoint"))!;
        Assert.Equal(Kari, (string?)kept["actor"]!["id"]);
        Assert.Equal("autosave", (string?)kept["reason"]);
        Assert.Equal("Kari's", (string?)(await ola.GetJson($"entries/{id}/versions/{kept["id"]}")).Expect(HttpStatusCode.OK).Json["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_draft_someone_else_saved_a_version_of_is_still_kept_in_its_writers_name()
    {
        const string Ola = "ola@example.com";
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:editor:0"] = "content.read",
            ["Aronia:Access:Roles:editor:1"] = "content.write",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
        });
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, "Ola", ["content:read", "content:write"], Ct));
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        static JsonObject Summary(string text) => new() { ["set"] = new JsonObject { ["summary"] = text } };
        (await kari.PatchJson($"entries/{id}", Summary("Kari's"))).Expect(HttpStatusCode.OK);
        (await ola.PostJson($"entries/{id}/checkpoints")).Expect(HttpStatusCode.Created);
        (await ola.PatchJson($"entries/{id}", Summary("Ola's"))).Expect(HttpStatusCode.OK);

        var kept = await HistoryAsync(host, id, "?kind=checkpoint");
        Assert.Equal([(Kari, "autosave"), (Ola, "save")], kept.Select(v => ((string)v!["actor"]!["id"]!, (string)v["reason"]!)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_draft_is_kept_as_written_in_its_writers_name_once(bool onlyInChangeset)
    {
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:editor:0"] = "content.read",
            ["Aronia:Access:Roles:editor:1"] = "content.write",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
        });
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        string id;
        string? changeset = null;
        if (onlyInChangeset)
        {
            changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
            var page = Entries.LandingPage("spring", "Spring", site: "main");
            page["changeset"] = changeset;
            id = (string)(await host.Authoring.PostJson("entries", page)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        }
        else
        {
            id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        }
        JsonObject InLayer(JsonObject body)
        {
            body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
            return body;
        }
        (await kari.PatchJson($"entries/{id}", InLayer(new JsonObject { ["set"] = new JsonObject { ["summary"] = "Kari's" } }))).Expect(HttpStatusCode.OK);

        var first = (await host.Authoring.PostJson($"entries/{id}/checkpoints", InLayer(new JsonObject { ["asWritten"] = true }))).Expect(HttpStatusCode.Created).Json["versions"]!.AsArray();
        var again = (await host.Authoring.PostJson($"entries/{id}/checkpoints", InLayer(new JsonObject { ["asWritten"] = true }))).Expect(HttpStatusCode.Created).Json["versions"]!.AsArray();
        Assert.Equal(first.Select(v => (string)v!["id"]!), again.Select(v => (string)v!["id"]!));
        var version = Assert.Single(first);
        Assert.Equal((Kari, "autosave"), ((string)version!["actor"]!["id"]!, (string)version["reason"]!));

        var both = await host.Authoring.PostJson($"entries/{id}/checkpoints", InLayer(new JsonObject { ["asWritten"] = true, ["set"] = new JsonObject { ["summary"] = "Mine" } }));
        Assert.Equal("badInput", (string?)both.Expect(HttpStatusCode.BadRequest).Json["reason"]);
    }

    [Fact]
    public async Task A_checkpoints_own_values_are_checked_as_a_write_of_them_is()
    {
        await using var host = await Hosts.StartAsync();
        var panel = await Entries.CreateAsync(host, new JsonObject { ["type"] = "panel", ["site"] = "main", ["fields"] = new JsonObject { ["key"] = "one", ["heading"] = "Panel" } });
        var topic = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Bread" } });
        var many = new JsonObject();
        for (var i = 0; i <= Operations.Entries.UpdateEntry.MaxPaths; i++)
        {
            many[$"field{i}"] = "x";
        }
        foreach (var (id, set) in new[]
        {
            (panel, new JsonObject { ["key"] = "two" }),
            (panel, many),
            (topic, new JsonObject { ["parent"] = new JsonObject { ["id"] = topic } }),
        })
        {
            var write = await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["target"] = "shared", ["set"] = set.DeepClone() });
            var version = await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["target"] = "shared", ["set"] = set.DeepClone() });
            Assert.InRange((int)write.Status, 400, 499);
            Assert.Equal((write.Status, (string?)write.Json["reason"], ((string?)write.Json["detail"])?.Replace("entries.update", "drafts.checkpoint", StringComparison.Ordinal)),
                (version.Status, (string?)version.Json["reason"], (string?)version.Json["detail"]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_checkpoint_with_values_of_its_own_keeps_them_and_leaves_the_draft_as_it_is(bool draft)
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        if (draft)
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Saved", ["heading"] = "Drafted" } })).Expect(HttpStatusCode.OK);
        }
        var before = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;

        var body = new JsonObject { ["target"] = "shared", ["note"] = "Not chosen", ["set"] = new JsonObject { ["summary"] = "Not saved" } };
        var made = Assert.Single((await host.Authoring.PostJson($"entries/{id}/checkpoints", body)).Expect(HttpStatusCode.Created).Json["versions"]!.AsArray())!;
        Assert.Equal("Not chosen", (string?)made["note"]);
        var fields = (await host.Authoring.GetJson($"entries/{id}/versions/{made["id"]}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Not saved", (string?)fields["summary"]);
        Assert.Equal(draft ? "Drafted" : "Home", (string?)fields["heading"]);
        Assert.True(JsonNode.DeepEquals(before, (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json));

        // Checked as a write is, and brought back as any version.
        (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["set"] = new JsonObject { ["nothing"] = "x" } })).Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        (await host.Authoring.PostJson($"entries/{id}/versions/{made["id"]}/restore", new JsonObject { ["fields"] = new JsonArray("summary") })).Expect(HttpStatusCode.OK);
        Assert.Equal("Not saved", (string?)(await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_part_keeps_its_newest_number_and_an_autosave_never_repeats_a_save()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PostJson($"entries/{id}/checkpoints")).Problem(HttpStatusCode.NotFound, "not_found", "draft");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "One" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/checkpoints")).Expect(HttpStatusCode.Created);

        // An old checkpoint that is a part's newest version stays, so a number is never handed out twice.
        host.Clock.Advance(TimeSpan.FromDays(91));
        Assert.Equal(0, await PruneAsync(host));
        // The save already holds the draft as it stood, so the next bucket's first write copies nothing.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Two" } })).Expect(HttpStatusCode.OK);
        Assert.Equal(new[] { 2, 1 }, await NumbersAsync(host, id));
        (await host.Authoring.PostJson($"entries/{id}/checkpoints")).Expect(HttpStatusCode.Created);
        Assert.Equal(1, await PruneAsync(host));
        Assert.Equal(new[] { 3, 1 }, await NumbersAsync(host, id));
    }

    private static async Task<int[]> NumbersAsync(Aronia.Testing.AroniaTestHost host, string id) =>
        [.. (await HistoryAsync(host, id)).Select(v => (int)v!["number"]!)];

    private static async Task<int> PruneAsync(Aronia.Testing.AroniaTestHost host)
    {
        var run = (await host.Authoring.PostJson("jobs/versions.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        return (int)(await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["checkpoints"]!;
    }

    [Fact]
    public async Task Restore_writes_a_version_into_the_shared_draft_or_a_changeset_through_the_write_path()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:writer:0"] = "content.read",
            ["Aronia:Access:Roles:writer:1"] = "content.write",
        });
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("hello", "Hello", author, parent: root, extra: new JsonObject { ["summary"] = "First" }));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["seo.title"] = "Search" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        var v1 = (await HistoryAsync(host, article, "?locale=en&kind=published"))[0]!;
        Assert.Equal("en", (string?)v1["locale"]);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Hello again", ["summary"] = "Second", ["seo.title"] = "Other" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        // Into the shared draft: a patch of the version's values; published stays as it is.
        var restored = (await host.Authoring.PostJson($"entries/{article}/versions/{v1["id"]}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("shared", (string?)restored["target"]!["kind"]);
        Assert.Equal("Hello", (string?)restored["entry"]!["fields"]!["heading"]);
        Assert.Equal("First", (string?)restored["entry"]!["fields"]!["summary"]);
        Assert.Equal(["heading", "summary", "seo"], JsonAssert.Strings(restored["draft"]!["changedFields"]));
        Assert.Equal("entries.update", (string?)restored["undo"]!["operation"]);
        var live = (await host.Query.GetJson($"entries/{article}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Hello again", (string?)live["fields"]!["heading"]);

        // Into a changeset, only some fields: the part is forked, and the shared draft doesn't move.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Back to the start" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var forked = (await host.Authoring.PostJson($"entries/{article}/versions/{v1["id"]}/restore", new JsonObject { ["changeset"] = changeset, ["fields"] = new JsonArray("summary") }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(changeset, (string?)forked["target"]!["changeset"]!["id"]);
        Assert.Equal("First", (string?)forked["entry"]!["fields"]!["summary"]);
        Assert.Equal("Hello again", (string?)forked["entry"]!["fields"]!["heading"]);
        Assert.Equal(["summary"], JsonAssert.Strings(forked["draft"]!["changedFields"]));
        var shared = (await host.Authoring.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Hello", (string?)shared["fields"]!["heading"]);

        // The invariant part's version restores invariant fields; a field of the other part is refused.
        var invariant = (await HistoryAsync(host, article, "?locale=invariant"))[0]!;
        Assert.Null(invariant["locale"]);
        (await host.Authoring.PostJson($"entries/{article}/versions/{invariant["id"]}/restore", new JsonObject { ["fields"] = new JsonArray("heading"), ["target"] = "shared" }))
            .Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        (await host.Authoring.PostJson($"entries/{article}/versions/{invariant["id"]}/restore", new JsonObject { ["fields"] = new JsonArray("publishedOn"), ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);

        // Field permissions hold: restoring seo needs the permission its writes need.
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Writer", ["roles"] = new JsonArray("writer"), ["scopes"] = new JsonArray("content:read", "content:write"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var writer = host.CreateAuthoringClient(token);
        var v2 = (await HistoryAsync(host, article, "?locale=en&kind=published"))[0]!;
        (await writer.PostJson($"entries/{article}/versions/{v2["id"]}/restore", new JsonObject { ["target"] = "shared" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await writer.PostJson($"entries/{article}/versions/{v2["id"]}/restore", new JsonObject { ["target"] = "shared", ["fields"] = new JsonArray("heading", "summary") }))
            .Expect(HttpStatusCode.OK);

        // Another entry's version, or none at all, is not found.
        (await host.Authoring.PostJson($"entries/{author}/versions/{v1["id"]}/restore", new JsonObject { ["target"] = "shared" }))
            .Problem(HttpStatusCode.NotFound, "not_found", "version");
    }

    [Fact]
    public async Task A_changeset_drafts_checkpoints_carry_the_changeset_and_a_version_reads_through_the_key_history()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["summary"] = "Spring" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/checkpoints")).Problem(HttpStatusCode.NotFound, "not_found", "draft");
        var save = (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(changeset, (string?)save["target"]!["changeset"]!["id"]);
        Assert.Equal(changeset, (string?)save["versions"]![0]!["changeset"]);
        Assert.Single(await HistoryAsync(host, id, $"?changeset={changeset}"));

        // A version stored under the field's earlier key (landingPage.heading was renamed from title) reads as the field.
        var version = (string)save["versions"]![0]!["id"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = (data - 'heading') || jsonb_build_object('title', 'Old title') WHERE id = $1", Guid.Parse(version));
        var read = (await host.Authoring.GetJson($"entries/{id}/versions/{version}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Old title", (string?)read["fields"]!["heading"]);
        Assert.Equal("landingPage", (string?)read["type"]);
        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Old title", (string?)restored["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task A_versions_list_and_version_read_find_an_entry_created_in_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Draft" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = "Ola" },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        var checkpoint = (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["changeset"] = changeset, ["note"] = "Saved in Draft" }))
            .Expect(HttpStatusCode.Created).Json;
        var version = (string)checkpoint["versions"]![0]!["id"]!;

        // The entry exists only in the changeset: the versions list without it doesn't find the entry.
        (await host.Authoring.GetJson($"entries/{id}/versions")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        // The versions list reads the entry in the layer the changeset names, and lists its checkpoints.
        var listed = await HistoryAsync(host, id, $"?changeset={changeset}");
        var item = listed.Single(v => (string?)v!["id"] == version)!;
        Assert.Equal(changeset, (string?)item["changeset"]);
        Assert.Equal("Saved in Draft", (string?)item["note"]);
        Assert.All(listed, v => Assert.Equal(changeset, (string?)v!["changeset"]));

        // The version read takes the layer of the version it reads, and a version it doesn't have says no more than before.
        var read = (await host.Authoring.GetJson($"entries/{id}/versions/{version}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Ola", (string?)read["fields"]!["name"]);
        (await host.Authoring.GetJson($"entries/{id}/versions/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        // Restoring a version of an entry created in a changeset works in that changeset, and nowhere else.
        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Ola", (string?)restored["entry"]!["fields"]!["name"]);

        // An unknown changeset is not found once the entry is found.
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.GetJson($"entries/{published}/versions?changeset={Guid.CreateVersion7()}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }

    [Fact]
    public async Task A_reader_limited_to_another_site_cant_learn_of_an_entry_in_a_changeset()
    {
        await using var host = await Aronia.Testing.AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Roles:mainReader:0"] = "content.read",
                ["Aronia:Access:Grants:main-reader@example.com:Roles:0"] = "mainReader",
                ["Aronia:Access:Grants:main-reader@example.com:Site"] = "main",
            });
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Draft" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var body = Entries.LandingPage("hidden", "Hidden", site: "docs");
        body["changeset"] = changeset;
        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        var version = (string)(await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.Created).Json["versions"]![0]!["id"]!;

        var token = await host.Services.IssueUserTokenAsync("main-reader@example.com", "Main reader", ["admin"], Ct);
        using var reader = host.CreateAuthoringClient(token);
        // The entry is in the docs site: the changeset doesn't show it to a reader limited to main, and a bogus version
        // and a bogus changeset answer as the real ones do.
        var listed = (await reader.GetJson($"entries/{id}/versions?changeset={changeset}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var listedUnknown = (await reader.GetJson($"entries/{id}/versions?changeset={Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.Equal((string?)listed["detail"], (string?)listedUnknown["detail"]);
        var read = (await reader.GetJson($"entries/{id}/versions/{version}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var readUnknown = (await reader.GetJson($"entries/{id}/versions/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.Equal((string?)read["detail"], (string?)readUnknown["detail"]);
    }

    [Fact]
    public async Task A_missing_entry_is_not_found_before_its_versions_are_looked_up()
    {
        await using var host = await Hosts.StartAsync();
        var id = Guid.CreateVersion7();
        (await host.Authoring.GetJson($"entries/{id}/versions")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"entries/{id}/versions?changeset={Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"entries/{id}/versions/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task An_entry_created_in_a_changeset_goes_with_its_checkpoints()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Draft" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = "Ola" },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));
    }
}
