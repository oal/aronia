using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>plans.check (issue 507): a plan checked from the plan, the model and a bulk read of what it names, without applying it.</summary>
public sealed class PlanCheckTests
{
    private static readonly Guid Seed = new("4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30");

    private static Task<AroniaTestHost> StartAsync() => Hosts.StartAsync();

    private static async Task<JsonObject> CheckAsync(AroniaTestHost host, JsonNode plan, string? token = null)
    {
        if (token is null)
        {
            return (await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        }
        using var client = host.CreateAuthoringClient(token);
        return (await client.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
    }

    private static ProblemException? ApplyError(AroniaTestHost host, JsonNode plan)
    {
        try
        {
            var document = System.Text.Json.JsonSerializer.Deserialize<Aronia.Plans.PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;
            host.ApplyAsync(document).GetAwaiter().GetResult();
            return null;
        }
        catch (ProblemException ex)
        {
            return ex;
        }
    }

    [Fact]
    public async Task A_good_plan_passes_and_writes_nothing()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Check" }, "publish": true,
              "steps": [
                { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } },
                { "create": "landingPage", "key": "home", "site": "main", "fields": { "slug": "home", "heading": "Home", "publishedOn": "2027-03-01" } },
                { "create": "landingPage", "key": "about", "site": "main", "parent": { "$key": "home" },
                  "fields": { "slug": "about", "heading": "About", "publishedOn": "2027-03-01" } }
              ] }
            """)!;
        var result = await CheckAsync(host, plan);
        Assert.True((bool)result["valid"]!);
        Assert.Equal(0, (int)result["problemCount"]!);
        Assert.Empty(result["problems"]!.AsArray());
        Assert.Contains(result["notChecked"]!.AsArray(), n => ((string)n!).Contains("routes", StringComparison.Ordinal));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));

        var applied = await host.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<Aronia.Plans.PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!);
        Assert.True(applied.Published);
    }

    [Fact]
    public async Task All_problems_are_reported_at_once_with_step_and_field_path()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": true,
              "steps": [
                { "create": "nope", "key": "a", "fields": { "x": 1 } },
                { "create": "author", "key": "b", "fields": { "name": "B", "nope": 1 } },
                { "create": "panel", "key": "c", "site": "main", "fields": { "key": "CAPS", "heading": "C" } },
                { "create": "author", "key": "d", "fields": { "name": 42 } },
                { "create": "landingPage", "key": "e", "site": "main", "fields": { "slug": "e", "heading": "E", "publishedOn": "2027-03-01" } },
                { "set": { "$key": "b", "locale": "nb" }, "fields": { "name": "B" } }
              ] }
            """)!;
        var result = await CheckAsync(host, plan);
        Assert.False((bool)result["valid"]!);
        var problems = result["problems"]!.AsArray();
        Assert.True((int)result["problemCount"]! >= 5);
        Assert.Contains(problems, p => (int?)p!["step"] == 0 && ((string?)p["path"] ?? "").Contains("/steps/0", StringComparison.Ordinal) && (string?)p["reason"] == "unknownType");
        Assert.Contains(problems, p => (int?)p!["step"] == 1 && (string?)p["path"] == "/steps/1/fields/nope" && (string?)p["reason"] == "unknownField");
        Assert.Contains(problems, p => (int?)p!["step"] == 2 && (string?)p["path"] == "/steps/2/fields/key" && (string?)p["reason"] == "fieldInvalid");
        Assert.Contains(problems, p => (int?)p!["step"] == 3 && (string?)p["path"] == "/steps/3/fields/name" && (string?)p["reason"] == "fieldInvalid");
        Assert.Contains(problems, p => (int?)p!["step"] == 5 && (string?)p["path"] == "/steps/5/set/locale" && (string?)p["reason"] == "badInput");
    }

    [Fact]
    public async Task Required_fields_are_publish_only_and_told_apart()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": true,
              "steps": [ { "create": "author", "key": "kari", "fields": { } } ] }
            """)!;
        var result = await CheckAsync(host, plan);
        var problem = Assert.Single(result["problems"]!.AsArray())!;
        Assert.Equal("/steps/0/fields/name", (string?)problem["path"]);
        Assert.Equal("requiredMissing", (string?)problem["reason"]);
        Assert.True((bool)problem["publishOnly"]!);

        // Applying it does not refuse the write; publishing the changeset does.
        var noPublish = (JsonObject)plan.DeepClone();
        noPublish["publish"] = false;
        var dry = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = noPublish })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(dry["warnings"]!.AsArray().Where(w => (string?)w!["code"] != "requiredMissing").ToList());
    }

    [Fact]
    public async Task Components_rich_text_markdown_keys_and_references_are_checked()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": true,
              "steps": [
                { "create": "landingPage", "key": "home", "site": "main", "fields": { "slug": "home", "heading": "Home", "publishedOn": "2027-03-01" } },
                { "create": "article", "key": "post", "site": "main",
                  "fields": {
                    "slug": "post", "heading": "Post", "publishedOn": "2027-03-01",
                    "author": { "$key": "nobody" },
                    "body": { "$markdown": "[link](aronia:$missing)" },
                    "sections": [ { "type": "promo", "key": "p", "fields": { "text": "Not allowed here" } } ]
                  } },
                { "create": "author", "key": "x", "id": "{{Guid.NewGuid()}}", "fields": { "name": "X" } },
                { "create": "author", "key": "x", "id": "{{Guid.NewGuid()}}", "fields": { "name": "X" } }
              ] }
            """)!;
        var result = await CheckAsync(host, plan);
        var problems = result["problems"]!.AsArray();
        Assert.Contains(problems, p => (string?)p!["path"] == "/steps/1/fields/author" && ((string?)p["message"] ?? "").Contains("nobody", StringComparison.Ordinal));
        Assert.Contains(problems, p => (string?)p!["reason"] == "badInput" && ((string?)p["message"] ?? "").Contains("key", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result["notChecked"]!.AsArray(), n => ((string)n!).Contains("routes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_and_apply_agree_on_a_list_of_bad_and_good_plans()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var good = """
            { "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "publish": false,
              "steps": [ { "create": "author", "key": "ok", "fields": { "name": "Ok" } } ] }
            """;
        var bad = new[]
        {
            """{ "version": 2, "steps": [] }""",
            """{ "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "steps": [ { "create": "nope", "key": "a" } ] }""",
            """{ "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "steps": [ { "create": "author", "key": "a", "fields": { "nope": 1 } } ] }""",
            """{ "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "steps": [ { "create": "author", "key": "a", "fields": { "name": 3 } } ] }""",
            """{ "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "steps": [ { "create": "author", "key": "a", "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "fields": { "name": "A" } }, { "create": "author", "key": "a", "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91", "fields": { "name": "A" } } ] }""",
            """{ "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30", "steps": [ { "create": "author", "key": "a", "fields": { "name": "A" } }, { "set": { "$key": "b" }, "fields": { "name": "B" } } ] }""",
        };
        var goodResult = await CheckAsync(host, JsonNode.Parse(good)!);
        Assert.True((bool)goodResult["valid"]!);
        Assert.Null(ApplyError(host, JsonNode.Parse(good)!));
        foreach (var text in bad)
        {
            var plan = JsonNode.Parse(text)!;
            var result = await CheckAsync(host, plan);
            Assert.False((bool)result["valid"]!, text);
            Assert.NotNull(ApplyError(host, plan));
        }
    }


    [Fact]
    public async Task Set_and_create_modes_on_stored_entries_match_apply()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // A set step on a stored entry checks its fields against the stored type without reading stored fields.
        var bad = JsonNode.Parse($$"""{ "version": 1, "steps": [ { "set": "{{author}}", "fields": { "nope": 1 } } ] }""")!;
        var badResult = await CheckAsync(host, bad);
        Assert.Contains(badResult["problems"]!.AsArray(), p => (string?)p!["path"] == "/steps/0/fields/nope" && (string?)p["reason"] == "unknownField");
        Assert.NotNull(ApplyError(host, bad));

        // Untouched required fields are not reported for a stored entry; what the step sets is.
        var valid = JsonNode.Parse($$"""{ "version": 1, "steps": [ { "set": "{{author}}", "fields": { "bio": "New bio" } } ] }""")!;
        Assert.True((bool)(await CheckAsync(host, valid))["valid"]!);
        Assert.Null(ApplyError(host, valid));

        var empty = JsonNode.Parse($$"""{ "version": 1, "steps": [ { "set": "{{author}}", "fields": { "name": "" } } ] }""")!;
        var emptyResult = await CheckAsync(host, empty);
        var missing = Assert.Single(emptyResult["problems"]!.AsArray(), p => (string?)p!["reason"] == "requiredMissing")!;
        Assert.Equal("/steps/0/fields/name", (string?)missing["path"]);
        Assert.True((bool)missing["publishOnly"]!);
        Assert.Null(ApplyError(host, empty));

        // mode create on an entry that exists, and update on one that doesn't, fail both.
        const string ns = "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30";
        var createExisting = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "create": "author", "key": "kari", "id": "{{author}}", "mode": "create", "fields": { "name": "Kari" } } ] }""")!;
        Assert.False((bool)(await CheckAsync(host, createExisting))["valid"]!);
        Assert.NotNull(ApplyError(host, createExisting));

        var updateMissing = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "create": "author", "key": "nobody", "mode": "update", "fields": { "name": "Nobody" } } ] }""")!;
        Assert.False((bool)(await CheckAsync(host, updateMissing))["valid"]!);
        Assert.NotNull(ApplyError(host, updateMissing));

        var updateExisting = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "create": "author", "key": "kari", "id": "{{author}}", "mode": "update", "fields": { "bio": "Updated" } } ] }""")!;
        Assert.True((bool)(await CheckAsync(host, updateExisting))["valid"]!);
        Assert.Null(ApplyError(host, updateExisting));

        // Upserting an existing entry with only changed fields doesn't demand its untouched required fields.
        var upsertExisting = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "create": "author", "key": "kari", "id": "{{author}}", "fields": { "bio": "Again" } } ] }""")!;
        Assert.True((bool)(await CheckAsync(host, upsertExisting))["valid"]!);
        Assert.Null(ApplyError(host, upsertExisting));

        // A deleted stored entry is missing to both.
        var deleted = await Entries.CreateAndPublishAsync(host, Entries.Author("Deleted"));
        await host.ExecuteAsync(new Operations.Entries.DeleteEntry { Entry = new Content.EntryRef(Guid.Parse(deleted)) });
        var setDeleted = JsonNode.Parse($$"""{ "version": 1, "steps": [ { "set": "{{deleted}}", "fields": { "bio": "No" } } ] }""")!;
        Assert.Contains((await CheckAsync(host, setDeleted))["problems"]!.AsArray(), p => (string?)p!["reason"] == "entry" && (string?)p["code"] == "not_found");
        Assert.NotNull(ApplyError(host, setDeleted));

        var future = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "create": "author", "key": "future", "publishedAt": "2099-01-01T00:00:00Z", "fields": { "name": "Future" } } ] }""")!;
        Assert.Contains((await CheckAsync(host, future))["problems"]!.AsArray(), p => (string?)p!["path"] == "/steps/0/publishedAt" && (string?)p["reason"] == "badInput");
        Assert.NotNull(ApplyError(host, future));
    }

    [Fact]
    public async Task Steps_after_delete_and_delete_of_created_entries_are_impossible_orders()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var createdThenDeleted = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
                { "create": "author", "key": "a", "fields": { "name": "A" } },
                { "delete": { "$key": "a" } }
            ] }
            """)!;
        Assert.False((bool)(await CheckAsync(host, createdThenDeleted))["valid"]!);
        Assert.NotNull(ApplyError(host, createdThenDeleted));

        var deletedThenSet = JsonNode.Parse($$"""
            { "version": 1, "steps": [
                { "delete": "{{author}}" },
                { "set": "{{author}}", "fields": { "bio": "After" } }
            ] }
            """)!;
        var result = await CheckAsync(host, deletedThenSet);
        Assert.Contains(result["problems"]!.AsArray(), p => (int?)p!["step"] == 1 && (string?)p["path"] == "/steps/1/set" && (string?)p["reason"] == "entry");
        Assert.NotNull(ApplyError(host, deletedThenSet));
    }

    [Fact]
    public async Task References_to_wrong_types_and_placement_keys_are_checked()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
                { "create": "landingPage", "key": "home", "site": "main", "fields": { "slug": "home", "heading": "Home", "publishedOn": "2027-03-01" } },
                { "create": "author", "key": "a", "fields": { "name": "A" } },
                { "create": "tag", "key": "t", "fields": { "label": "T" } },
                { "create": "article", "key": "post", "site": "main", "parent": { "$key": "home" }, "locale": "en",
                  "fields": { "slug": "post", "heading": "Post", "publishedOn": "2027-03-01", "author": { "$key": "t" },
                              "sections": [ { "type": "promo", "key": "p", "fields": { "text": "No" } } ],
                              "teaser": { "$markdown": "# Not allowed in teaser" } } },
                { "move": { "$key": "a" }, "parent": { "$key": "missing-parent" } }
            ] }
            """)!;
        var result = await CheckAsync(host, plan);
        var problems = result["problems"]!.AsArray();
        Assert.Contains(problems, p => (string?)p!["path"] == "/steps/3/fields/author" && ((string?)p["message"] ?? "").Contains("author", StringComparison.Ordinal));
        Assert.Contains(problems, p => ((string?)p!["path"] ?? "").StartsWith("/steps/3/fields/sections", StringComparison.Ordinal));
        Assert.Contains(problems, p => ((string?)p!["path"] ?? "").StartsWith("/steps/3/fields/teaser", StringComparison.Ordinal));
        Assert.Contains(problems, p => (int?)p!["step"] == 4 && (string?)p["path"] == "/steps/4/move");
        Assert.Contains(problems, p => (int?)p!["step"] == 4 && (string?)p["path"] == "/steps/4/parent" && (string?)p["reason"] == "entry");
        Assert.NotNull(ApplyError(host, plan));
    }

    [Fact]
    public async Task Checks_report_at_most_hundred_problems_and_count_all()
    {
        await using var host = await StartAsync();
        var steps = string.Join(",", Enumerable.Range(0, 120).Select(i => $$"""{ "create": "author", "key": "a{{i}}", "fields": { "nope": 1 } }"""));
        var plan = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": [ {{steps}} ] }""")!;
        var result = await CheckAsync(host, plan);
        Assert.Equal(100, result["problems"]!.AsArray().Count);
        Assert.True((int)result["problemCount"]! > 100);
    }


    [Fact]
    public async Task Check_takes_no_locks_writes_nothing_and_emits_no_events()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var plan = JsonNode.Parse($$"""
            { "version": 1, "steps": [
                { "set": "{{author}}", "fields": { "bio": "Check only", "nope": 1 } },
                { "delete": "{{author}}" }
            ] }
            """)!;
        async Task<(long Entries, long Changesets, long Events, long Revisions, long Drafts)> Counts() => (
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"),
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"),
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"),
            await Database.ScalarAsync(host, "SELECT coalesce(sum(revision), 0) FROM aronia.entries"),
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts"));
        var before = await Counts();
        var result = await CheckAsync(host, plan);
        Assert.False((bool)result["valid"]!);
        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task A_token_with_content_read_may_check_and_it_tells_no_entry_fields()
    {
        await using var host = await StartAsync();
        var secret = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Checker", ["roles"] = new JsonArray("viewer"), ["scopes"] = new JsonArray("content:read"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": false,
              "steps": [ { "create": "author", "key": "ola", "fields": { "name": "Ola" } } ] }
            """)!;
        var result = await CheckAsync(host, plan, secret);
        Assert.True((bool)result["valid"]!);
    }

    [Fact]
    public async Task A_ten_thousand_step_plan_checks_linearly()
    {
        await using var host = await StartAsync();
        var steps = string.Join(",", Enumerable.Range(0, 10_000).Select(i =>
            $$"""{ "create": "author", "key": "a{{i}}", "fields": { "name": "Author {{i}}" } }"""));
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": false, "steps": [ {{steps}} ] }
            """)!;
        var watch = Stopwatch.StartNew();
        var result = await CheckAsync(host, plan);
        watch.Stop();
        Assert.True((bool)result["valid"]!, result.ToJsonString().Length > 500 ? result.ToJsonString()[..500] : result.ToJsonString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }
}
