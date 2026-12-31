using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Plans;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>plans.check (issue 507): a plan checked from the plan, the model and a bulk read of what it names, without applying it.</summary>
public sealed class PlanCheckTests
{
    private static readonly Guid Seed = new("4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30");

    private static Task<AroniaTestHost> StartAsync() => Hosts.StartAsync();

    private static async Task<JsonObject> CheckAsync(AroniaTestHost host, JsonNode plan, string? token = null, bool empty = false)
    {
        var body = new JsonObject { ["plan"] = plan.DeepClone() };
        if (empty)
        {
            body["empty"] = true;
        }
        if (token is null)
        {
            return (await host.Authoring.PostJson("plans/check", body)).Expect(HttpStatusCode.OK).Json;
        }
        using var client = host.CreateAuthoringClient(token);
        return (await client.PostJson("plans/check", body)).Expect(HttpStatusCode.OK).Json;
    }

    private static Task<JsonObject> CheckEmptyAsync(AroniaTestHost host, JsonNode plan, string? token = null) =>
        CheckAsync(host, plan, token, empty: true);

    private static PlanDocument Document(JsonNode plan) =>
        System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;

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
        var notChecked = result["notChecked"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Contains(notChecked, n => n.Contains("routes", StringComparison.Ordinal));
        Assert.Contains(notChecked, n => n.Contains("content.write", StringComparison.Ordinal) && n.Contains("content.publish", StringComparison.Ordinal)
            && n.Contains("content.visibility", StringComparison.Ordinal) && n.Contains("content.backdate", StringComparison.Ordinal));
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
        var draft = await CheckAsync(host, noPublish);
        Assert.True((bool)draft["valid"]!);
        Assert.Equal(0, (int)draft["problemCount"]!);
        Assert.Equal(1, (int)draft["warningCount"]!);
        Assert.Empty(draft["problems"]!.AsArray());
        var warning = Assert.Single(draft["warnings"]!.AsArray())!;
        Assert.Equal("requiredMissing", (string?)warning["reason"]);
        Assert.True((bool)warning["publishOnly"]!);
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

    private sealed record ParityCase(string Name, Func<AroniaTestHost, Task<JsonNode>> Plan, Func<AroniaTestHost, Task<AroniaTestHost>>? Prepare = null, string? AllowedNotChecked = null);

    private static string EntryId(string key) => Aronia.Plans.DeterministicId.Create(Seed, key).ToString();

    private static JsonNode PlanJson(bool publish, params string[] steps) =>
        JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "publish": {{(publish ? "true" : "false")}}, "steps": [ {{string.Join(",", steps)}} ] }""")!;

    private static JsonNode PlanIn(Guid changeset, bool publish, params string[] steps) =>
        JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "changeset": { "id": "{{changeset}}", "title": "Layer" }, "publish": {{(publish ? "true" : "false")}}, "steps": [ {{string.Join(",", steps)}} ] }""")!;

    private static async Task<Guid> ApplySetupAsync(AroniaTestHost host, bool publish, params string[] steps)
    {
        var document = System.Text.Json.JsonSerializer.Deserialize<Aronia.Plans.PlanDocument>(PlanJson(publish, steps).ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        return (await host.ApplyAsync(document)).Changeset!.Value;
    }

    private static async Task<Guid> OpenChangesetAsync(AroniaTestHost host, string key, string type, string fields)
    {
        var document = System.Text.Json.JsonSerializer.Deserialize<Aronia.Plans.PlanDocument>(
            PlanJson(false, $$"""{ "create": "{{type}}", "key": "{{key}}", "fields": {{fields}} }""").ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        var result = await host.ApplyAsync(document);
        Assert.False(result.Published);
        return result.Changeset!.Value;
    }

    [Fact]
    public async Task Check_and_apply_agree_on_a_list_of_bad_and_good_plans()
    {
        const string GoodAuthor = """{ "create": "author", "key": "ok", "fields": { "name": "Ok" } }""";
        var cases = new List<ParityCase>
        {
            // The cases that already agreed.
            new("version 2", _ => Task.FromResult(JsonNode.Parse("""{ "version": 2, "steps": [] }""")!)),
            new("unknown type", _ => Task.FromResult(PlanJson(false, """{ "create": "nope", "key": "unknowntype" }"""))),
            new("unknown field", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "unknownfield", "fields": { "nope": 1 } }"""))),
            new("wrong value shape", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "badshape", "fields": { "name": 3 } }"""))),
            new("duplicate key ids", _ => Task.FromResult(PlanJson(false,
                $$"""{ "create": "author", "key": "dup", "id": "{{Guid.NewGuid()}}", "fields": { "name": "A" } }""",
                $$"""{ "create": "author", "key": "dup", "id": "{{Guid.NewGuid()}}", "fields": { "name": "A" } }"""))),
            new("set an undefined key", _ => Task.FromResult(PlanJson(false,
                """{ "create": "author", "key": "setundefined", "fields": { "name": "A" } }""",
                """{ "set": { "$key": "b" }, "fields": { "name": "B" } }"""))),
            new("good author", _ => Task.FromResult(PlanJson(false, GoodAuthor))),
            new("required field with publish false", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "requireddraft", "fields": { } }"""))),
            new("required field with publish true", _ => Task.FromResult(PlanJson(true, """{ "create": "author", "key": "requiredpublish", "fields": { } }"""))),
            new("fresh page needing a parent", _ => Task.FromResult(PlanJson(false, """{ "create": "legalPage", "key": "freshlegal", "site": "main", "fields": { "heading": "Legal" } }"""))),
            new("fresh page without a site", _ => Task.FromResult(PlanJson(false, """{ "create": "landingPage", "key": "freshnos", "fields": { "slug": "fresh-nos", "heading": "H", "publishedOn": "2027-03-01" } }"""))),
            new("mode create on an existing entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "createexisting", "fields": { "name": "Old" } }"""); return PlanJson(false, """{ "create": "author", "key": "createexisting", "mode": "create", "fields": { "name": "New" } }"""); }),
            new("mode update on a missing entry", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "updatemissing", "mode": "update", "fields": { "name": "New" } }"""))),

            // A. Check said valid, apply refused.
            new("create tag by a key that is a stored author (upsert)", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "wrongtypetag", "fields": { "name": "Kari One" } }"""); return PlanJson(false, """{ "create": "tag", "key": "wrongtypetag", "fields": { "label": "Tag" } }"""); }),
            new("create tag by a key that is a stored author (update)", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "wrongtypetagupdate", "fields": { "name": "Kari Two" } }"""); return PlanJson(false, """{ "create": "tag", "key": "wrongtypetagupdate", "mode": "update", "fields": { "label": "Tag" } }"""); }),
            new("create an entry that exists only in another open changeset", async _ => { await OpenChangesetAsync(_, "openupsert", "author", """{ "name": "Open" }"""); return PlanJson(false, """{ "create": "author", "key": "openupsert", "fields": { "name": "Again" } }"""); }),
            new("set an entry that exists only in another open changeset", async _ => { await OpenChangesetAsync(_, "openset", "author", """{ "name": "Open" }"""); return PlanJson(false, $$"""{ "set": { "id": "{{EntryId("openset")}}" }, "fields": { "bio": "No" } }"""); }),
            new("delete an entry that exists only in another open changeset", async _ => { await OpenChangesetAsync(_, "opendelete", "author", """{ "name": "Open" }"""); return PlanJson(false, $$"""{ "delete": { "id": "{{EntryId("opendelete")}}" } }"""); }),
            new("create an entry left in an abandoned changeset", async _ => { var cs = await OpenChangesetAsync(_, "leftabandoned", "author", """{ "name": "Left" }"""); await Database.ExecuteAsync(_, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "abandoned", cs); return PlanJson(false, """{ "create": "author", "key": "leftabandoned", "fields": { "name": "Again" } }"""); }),
            new("create an entry left in a published changeset", async _ => { var cs = await OpenChangesetAsync(_, "leftpublished", "author", """{ "name": "Left" }"""); await Database.ExecuteAsync(_, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "published", cs); return PlanJson(false, """{ "create": "author", "key": "leftpublished", "fields": { "name": "Again" } }"""); }),
            new("update an entry left in an abandoned changeset", async _ => { var cs = await OpenChangesetAsync(_, "leftupdate", "author", """{ "name": "Left" }"""); await Database.ExecuteAsync(_, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "abandoned", cs); return PlanJson(false, """{ "create": "author", "key": "leftupdate", "mode": "update", "fields": { "name": "Again" } }"""); }),
            new("upsert a deleted entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletedupsert", "fields": { "name": "Gone" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletedupsert"))) }); return PlanJson(false, """{ "create": "author", "key": "deletedupsert", "fields": { "name": "Again" } }"""); }),
            new("write a retired field on create", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "retiredcreate", "fields": { "name": "R", "nickname": "x" } }"""))),
            new("write a retired field on set", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "retiredset", "fields": { "name": "R" } }"""); return PlanJson(false, $$"""{ "set": { "id": "{{EntryId("retiredset")}}" }, "fields": { "nickname": "x" } }"""); }),
            new("write a retired field inside a component", _ => Task.FromResult(PlanJson(false, """{ "create": "article", "key": "retiredcomponent", "site": "docs", "fields": { "slug": "retired-component", "heading": "H", "publishedOn": "2027-03-01", "sections": [ { "type": "hero", "key": "h", "fields": { "headline": "Headline", "kicker": "x" } } ] } }"""))),
            new("set after unpublish", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "unpubset", "fields": { "name": "U" } }"""); var id = EntryId("unpubset"); return PlanJson(false, $$"""{ "unpublish": "{{id}}" }""", $$"""{ "set": "{{id}}", "fields": { "bio": "After" } }"""); }),

            // B. Check refused, apply accepted, for an entry that already exists.
            new("existing page without site", async _ => { await ApplySetupAsync(_, true, """{ "create": "landingPage", "key": "existingnos", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "existing-nos", "heading": "Home", "publishedOn": "2027-03-01" } }"""); return PlanJson(false, """{ "create": "landingPage", "key": "existingnos", "fields": { "heading": "Updated" } }"""); }),
            new("existing page needing a parent without parent", async _ => { await ApplySetupAsync(_, true, """{ "create": "landingPage", "key": "legalroot", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "legal-root", "heading": "Root", "publishedOn": "2027-03-01" } }""", """{ "create": "legalPage", "key": "existinglegal", "site": "main", "parent": { "$key": "legalroot" }, "fields": { "slug": "existing-legal", "heading": "Legal" } }"""); return PlanJson(false, """{ "create": "legalPage", "key": "existinglegal", "site": "main", "fields": { "heading": "Updated" } }"""); }),
            new("mode update with an unknown parent on an existing entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "landingPage", "key": "existingparent", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "existing-parent", "heading": "Home", "publishedOn": "2027-03-01" } }"""); return PlanJson(false, """{ "create": "landingPage", "key": "existingparent", "site": "main", "mode": "update", "parent": { "$key": "nope" }, "fields": { "heading": "Updated" } }"""); }),
            new("delete twice", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletetwice", "fields": { "name": "D" } }"""); var id = EntryId("deletetwice"); return PlanJson(false, $$"""{ "delete": "{{id}}" }""", $$"""{ "delete": "{{id}}" }"""); }),
            new("upsert an existing entry of a retired type", _ => Task.FromResult(PlanJson(false, """{ "create": "panel", "key": "retiredtypepanel", "fields": { "heading": "New" } }""")),
                async h => { await Entries.CreateAsync(h, new JsonObject { ["id"] = Guid.Parse(EntryId("retiredtypepanel")), ["type"] = "panel", ["site"] = "main", ["fields"] = new JsonObject { ["key"] = "panel-one", ["heading"] = "Old" } }); EditedModel.Use(m => SchemaPlanTests.Type(m, "panel")["retired"] = true); return await h.RestartAsync(); }),

            // Smaller parity cases: bad shapes are typed problems, and more step kinds agree.
            new("non-string $key target", _ => Task.FromResult(PlanJson(false, """{ "set": { "$key": 3 }, "fields": { "bio": "x" } }"""))),
            new("non-string id target", _ => Task.FromResult(PlanJson(false, """{ "set": { "id": 3 }, "fields": { "bio": "x" } }"""))),
            new("non-object set target", _ => Task.FromResult(PlanJson(false, """{ "set": 3, "fields": { "bio": "x" } }"""))),
            new("non-string $key in fields", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "badkeyfield", "fields": { "name": { "$key": 3 } } }"""))),
            new("non-string asset sha256", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "badasset", "fields": { "name": "A", "portrait": { "$asset": { "sha256": 3 } } } }"""))),
            new("create with mode update and no key or id", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "mode": "update", "fields": { "name": "Nobody" } }"""))),
            new("set an unknown nested path on a stored entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "nestedunknown", "fields": { "name": "Nested" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("nestedunknown")}}", "fields": { "nope.deep": "x" } }"""); }),
            new("set after delete", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletedthenset", "fields": { "name": "Deleted" } }"""); var id = EntryId("deletedthenset"); return PlanJson(false, $$"""{ "delete": "{{id}}" }""", $$"""{ "set": "{{id}}", "fields": { "bio": "After" } }"""); }),

            // Second-review parity: writes then take-down, named changeset changes/drafts, no fields, and the rules in notChecked.
            new("set then delete", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "writethen", "fields": { "name": "W" } }"""); var id = EntryId("writethen"); return PlanJson(false, $$"""{ "set": "{{id}}", "fields": { "bio": "B" } }""", $$"""{ "delete": "{{id}}" }"""); }),
            new("upsert then unpublish", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "upsertunpub", "fields": { "name": "Upsert U" } }"""); var id = EntryId("upsertunpub"); return PlanJson(false, $$"""{ "create": "author", "key": "upsertunpub", "fields": { "bio": "B" } }""", $$"""{ "unpublish": "{{id}}" }"""); }),
            new("changeset-created entry then delete", async _ => { var cs = await OpenChangesetAsync(_, "layercramed", "author", """{ "name": "L" }"""); return PlanIn(cs, false, $$"""{ "delete": "{{EntryId("layercramed")}}" }"""); }),
            new("changeset-edited entry then delete", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "layeredit", "fields": { "name": "E" } }"""); var id = EntryId("layeredit"); var cs = (await _.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(PlanJson(false, $$"""{ "set": "{{id}}", "fields": { "bio": "edited" } }""").ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value; return PlanIn(cs, false, $$"""{ "delete": "{{id}}" }"""); }),
            new("changeset-unpublished entry then set", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "layerunpub", "fields": { "name": "Layer U" } }"""); var id = EntryId("layerunpub"); var cs = (await _.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(PlanJson(false, $$"""{ "unpublish": "{{id}}" }""").ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value; return PlanIn(cs, false, $$"""{ "set": "{{id}}", "fields": { "bio": "after" } }"""); }),
            new("changeset-deleted entry then upsert", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "layerdelupsert", "fields": { "name": "Layer D" } }"""); var id = EntryId("layerdelupsert"); var cs = (await _.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(PlanJson(false, $$"""{ "delete": "{{id}}" }""").ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value; return PlanIn(cs, false, $$"""{ "create": "author", "key": "layerdelupsert", "fields": { "bio": "after" } }"""); }),
            new("upsert deleted entry without fields", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletednofields", "fields": { "name": "Deleted NF" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletednofields"))) }); return PlanJson(false, """{ "create": "author", "key": "deletednofields" }"""); }),
            new("upsert without fields after delete in the plan", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "nofieldstaken", "fields": { "name": "Taken NF" } }"""); var id = EntryId("nofieldstaken"); return PlanJson(false, $$"""{ "delete": "{{id}}" }""", """{ "create": "author", "key": "nofieldstaken" }"""); }),
            new("upsert without fields with a wrong locale", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "nofieldslocale", "fields": { "name": "Locale NF" } }"""); return PlanJson(false, """{ "create": "author", "key": "nofieldslocale", "locale": "xx" }"""); }),
            new("publishedAt differing from first publish on an existing entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "publishedatfirst", "publishedAt": "2020-01-01T00:00:00Z", "fields": { "name": "Pub First" } }"""); return PlanJson(false, """{ "create": "author", "key": "publishedatfirst", "publishedAt": "2021-01-01T00:00:00Z", "fields": { "bio": "b" } }"""); }, AllowedNotChecked: "publishedAt on an existing entry"),
            new("after on an existing entry that is not a tree page", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "afternontree", "fields": { "name": "After One" } }"""); await ApplySetupAsync(_, true, """{ "create": "author", "key": "afternontreeother", "fields": { "name": "After Two" } }"""); return PlanJson(false, $$"""{ "create": "author", "key": "afternontree", "after": "{{EntryId("afternontreeother")}}", "fields": { "bio": "b" } }"""); }),
            new("delete then unpublish of a never-published entry", async _ => { await Entries.CreateAsync(_, new JsonObject { ["id"] = Guid.Parse(EntryId("deleteunpubdraft")), ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Draft" } }); var id = EntryId("deleteunpubdraft"); return PlanJson(false, $$"""{ "delete": "{{id}}" }""", $$"""{ "unpublish": "{{id}}" }"""); }),

            // Fourth-review parity: the failing plans found across seeds, each as a named case.
            new("set then create update of one stored entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "note", "key": "warnattribution", "fields": { "heading": "W" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("warnattribution")}}", "fields": { "heading": null } }""", $$"""{ "create": "note", "key": "warnattribution", "mode": "update", "locale": "en", "fields": { "heading": null } }"""); }),
            new("two sets on one stored entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "note", "key": "twosets", "fields": { "heading": "W" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("twosets")}}", "fields": { "summary": "s" } }""", $$"""{ "set": "{{EntryId("twosets")}}", "fields": { "heading": null } }"""); }),
            new("duplicate create with a locale on a variant-less type", _ => Task.FromResult(PlanJson(false,
                $$"""{ "create": "author", "key": "duplicatecreate", "locale": "nb", "fields": { "internalNote": "i" } }""",
                """{ "create": "author", "key": "duplicatecreate" }"""))),
            new("set before a create of the same entry", _ => Task.FromResult(PlanJson(false,
                $$"""{ "set": "{{EntryId("setbeforecreate")}}", "fields": { "summary": "s" } }""",
                """{ "create": "article", "key": "setbeforecreate", "site": "main", "parent": { "$key": "parityroot" } }"""))),
            new("set then create on a stored entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "landingPage", "key": "setcreate", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "set-create", "heading": "S", "publishedOn": "2027-03-01" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("setcreate")}}", "fields": { "body": { "$markdown": "[x](aronia:$parityroot)" } } }""", $$"""{ "create": "landingPage", "key": "setcreate", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "heading": null } }"""); }),
            new("create on an abandoned entry then unpublish it", async _ => { var cs = await OpenChangesetAsync(_, "abandonedcreateunpub", "author", """{ "name": "A" }"""); await Database.ExecuteAsync(_, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "abandoned", cs); var id = EntryId("abandonedcreateunpub"); return PlanJson(false, $$"""{ "unpublish": "{{id}}" }""", """{ "create": "author", "key": "abandonedcreateunpub" }"""); }),
            new("create on an abandoned entry then delete it", async _ => { var cs = await OpenChangesetAsync(_, "abandonedcreatedel", "author", """{ "name": "A" }"""); await Database.ExecuteAsync(_, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "abandoned", cs); var id = EntryId("abandonedcreatedel"); return PlanJson(false, $$"""{ "delete": "{{id}}" }""", """{ "create": "author", "key": "abandonedcreatedel" }"""); }),
            new("upsert without fields on a deleted entry with visibility", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletednfvis", "fields": { "name": "V" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletednfvis"))) }); return PlanJson(false, """{ "create": "author", "key": "deletednfvis", "visibility": [ "public" ] }"""); }),
            new("upsert without fields on a deleted entry with after", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletednfafter", "fields": { "name": "A" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletednfafter"))) }); return PlanJson(false, $$"""{ "create": "author", "key": "deletednfafter", "after": "{{EntryId("parityroot")}}" }"""); }),
            new("upsert without fields on a deleted entry with before", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletednfbefore", "fields": { "name": "B" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletednfbefore"))) }); return PlanJson(false, $$"""{ "create": "author", "key": "deletednfbefore", "before": "{{EntryId("parityroot")}}" }"""); }),
            new("upsert without fields on a deleted entry with publishedAt", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletednfpubat", "fields": { "name": "P" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletednfpubat"))) }); return PlanJson(false, """{ "create": "author", "key": "deletednfpubat", "publishedAt": "2021-01-01T00:00:00Z" }"""); }, AllowedNotChecked: "publishedAt on an existing entry"),
            new("locale on an existing entry without fields", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "localenoexisting", "fields": { "name": "L" } }"""); return PlanJson(false, """{ "create": "author", "key": "localenoexisting", "locale": "zz", "visibility": [ "public" ] }"""); }),
            new("mode update before the upsert that creates the entry", _ => Task.FromResult(PlanJson(false, """{ "create": "legalPage", "key": "updatebeforecreate", "mode": "update", "fields": { "heading": "Updated" } }""", """{ "create": "legalPage", "key": "updatebeforecreate", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "update-before-create", "heading": "Created" } }"""))),
            new("move a non-tree page", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "movenontree", "fields": { "name": "M" } }"""); return PlanJson(false, $$"""{ "move": "{{EntryId("movenontree")}}", "parent": "{{EntryId("parityroot")}}" }"""); }),
            new("unpublish a drafted part in a named changeset", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "draftedunpub", "fields": { "name": "Drafted" } }"""); var id = EntryId("draftedunpub"); var cs = (await _.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(PlanJson(false, $$"""{ "set": "{{id}}", "fields": { "bio": "edited" } }""").ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value; return PlanIn(cs, false, $$"""{ "unpublish": "{{id}}" }"""); }),
            new("delete a stored entry with untouched required fields", async _ => { await ApplySetupAsync(_, true, """{ "create": "article", "key": "storeduntouchedwarn", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "stored-untouched-warn", "heading": "S", "publishedOn": "2027-03-01", "author": { "$key": "storeduntouchedauthor" } } }""", """{ "create": "author", "key": "storeduntouchedauthor", "fields": { "name": "Author" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("storeduntouchedwarn")}}", "fields": { "summary": "s" } }"""); }),

            // The longer parity runs' failing plans, each as a named case.
            new("set a variant to its default then unpublish the entry", async _ => { await ApplySetupAsync(_, true, """{ "create": "note", "key": "variantunpubwrite", "fields": { "heading": "H" } }"""); return PlanJson(true, $$"""{ "set": "{{EntryId("variantunpubwrite")}}", "locale": "nb", "fields": { "heading": null } }""", $$"""{ "unpublish": "{{EntryId("variantunpubwrite")}}" }"""); }, AllowedNotChecked: "whether a write changes anything"),
            new("two sets write an invariant field in two locales", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "warnlocales", "fields": { "name": "Locale A" } }"""); return PlanJson(false, $$"""{ "set": "{{EntryId("warnlocales")}}", "fields": { "email": "not an email", "name": "" } }""", $$"""{ "set": "{{EntryId("warnlocales")}}", "locale": "nb", "fields": { "name": "" } }"""); }),
            new("create an existing page then clear its heading", async _ => { await ApplySetupAsync(_, true, """{ "create": "landingPage", "key": "warnlanding", "site": "main", "parent": { "$key": "parityroot" }, "fields": { "slug": "warn-landing", "heading": "H", "publishedOn": "2027-03-01" } }"""); return PlanJson(false, $$"""{ "create": "landingPage", "key": "warnlanding", "fields": { "slug": "warn-landing", "heading": "H", "publishedOn": "2027-03-01" }, "parent": { "$key": "parityroot" } }""", $$"""{ "set": "{{EntryId("warnlanding")}}", "locale": "en", "fields": { "heading": null } }"""); }),
            new("duplicate create of a fresh tag with a later empty update", _ => Task.FromResult(PlanJson(false, """{ "create": "tag", "key": "duplicateemptytag" }""", """{ "create": "tag", "key": "duplicateemptytag", "mode": "update", "locale": "nb" }"""))),
            new("create a note then set invariant sections in another locale", _ => Task.FromResult(PlanJson(false, """{ "create": "note", "key": "variantnote", "locale": "en", "fields": { "heading": "H" } }""", """{ "set": { "$key": "variantnote" }, "locale": "nb", "fields": { "sections": [ { "type": "hero", "key": "k2", "fields": { "headline": "v" } } ] } }"""))),
            new("create a deleted entry without fields and with a locale", async _ => { await ApplySetupAsync(_, true, """{ "create": "author", "key": "deletedlocaleempty", "fields": { "name": "Deleted Empty" } }"""); await _.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(Guid.Parse(EntryId("deletedlocaleempty"))) }); return PlanJson(false, """{ "create": "author", "key": "deletedlocaleempty", "locale": "nb" }"""); }),
            new("invalid mode and locale on a fresh entry", _ => Task.FromResult(PlanJson(false, """{ "create": "author", "key": "modezapentry", "fields": { "name": "Mode Zap" }, "locale": "nb" }""", """{ "create": "author", "key": "modezapentry", "mode": "zap", "publishedAt": "2099-01-01T00:00:00Z", "locale": "xx" }""", """{ "create": "author", "key": "modezapentry", "mode": "create" }"""))),
        };

        var host = await EditedModel.StartAsync();
        var failures = new List<string>();
        try
        {
            await ApplySetupAsync(host, true, """{ "create": "landingPage", "key": "parityroot", "site": "main", "fields": { "slug": "parity-root", "heading": "Root", "publishedOn": "2027-03-01" } }""");
            foreach (var c in cases)
            {
                if (c.Prepare is not null)
                {
                    host = await c.Prepare(host);
                }
                var plan = await c.Plan(host);
                var check = await CheckAsync(host, plan);
                var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
                var checkValid = (bool)check["valid"]!;
                var applyOk = apply.Status is HttpStatusCode.OK or HttpStatusCode.Created;
                var allowed = c.AllowedNotChecked is { } required
                    && check["notChecked"]!.AsArray().Any(n => ((string?)n ?? "").Contains(required, StringComparison.Ordinal));
                if (checkValid != applyOk)
                {
                    if (!allowed)
                    {
                        failures.Add($"{c.Name}: check valid={checkValid}, apply {apply.Status}: {apply.Body?.ToJsonString()}; check: {check.ToJsonString()}");
                    }
                    continue;
                }
                if (!applyOk)
                {
                    var applyCode = (string?)apply.Json["code"];
                    var applyReason = (string?)apply.Json["reason"];
                    var matching = check["problems"]!.AsArray().Any(p => (string?)p!["code"] == applyCode && (string?)p["reason"] == applyReason);
                    if (!matching && !allowed)
                    {
                        failures.Add($"{c.Name}: apply refused {applyCode}/{applyReason}, check problems: {check["problems"]!.ToJsonString()}");
                    }
                }
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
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
        Assert.True((bool)emptyResult["valid"]!);
        Assert.Empty(emptyResult["problems"]!.AsArray());
        var missing = Assert.Single(emptyResult["warnings"]!.AsArray(), p => (string?)p!["reason"] == "requiredMissing")!;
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
        Assert.Contains(result["problems"]!.AsArray(), p => (int?)p!["step"] == 1 && (string?)p["path"] == "/steps/1/set" && (string?)p["reason"] == "badInput");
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
    public async Task Long_names_are_shortened_in_what_a_check_lists()
    {
        await using var host = await StartAsync();
        var name = new string('n', 300);
        var result = await CheckAsync(host, PlanJson(false,
            $$"""{ "create": "note", "key": "a", "fields": { "heading": "H", "{{name}}": { "$key": "inside" } } }""",
            $$"""{ "create": "landingPage", "key": "p", "site": "main", "fields": { "heading": "H", "slug": "p", "publishedOn": "2027-03-01", "extra": { "{{name}}1": { "$key": "one" }, "{{name}}2": { "$key": "two" } } } }"""));
        var shown = new string('n', 200) + "…";
        // An unknown field is refused as itself, and nothing is said about what it holds.
        var problem = Assert.Single(result["problems"]!.AsArray())!;
        Assert.Equal($"/steps/0/fields/{shown}", (string?)problem["path"]);
        Assert.Equal("unknownField", (string?)problem["reason"]);
        // Two names that look the same once they are shortened are still two places.
        Assert.Equal(2, (int)result["unresolvedKeyCount"]!);
        Assert.Equal([("one", $"/steps/1/fields/extra/{shown}"), ("two", $"/steps/1/fields/extra/{shown}")],
            result["unresolvedKeys"]!.AsArray().Select(k => ((string)k!["key"]!, (string)k["path"]!)).Order());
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

    [Fact]
    public async Task An_unresolved_key_is_not_also_reported_as_missing()
    {
        await using var host = await StartAsync();
        var plan = PlanJson(false, """{ "set": { "$key": "nobody" }, "fields": { "bio": "No" } }""");
        var result = await CheckAsync(host, plan);
        Assert.False((bool)result["valid"]!);
        Assert.Contains(result["problems"]!.AsArray(), p => (string?)p!["reason"] == "entry" && (string?)p!["code"] == "not_found");
        Assert.Empty(result["unresolvedKeys"]!.AsArray());
        Assert.Equal(0, (int)result["unresolvedKeyCount"]!);
    }

    [Fact]
    public async Task A_plan_over_the_check_step_limit_is_refused_typed()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:CheckStepLimit"] = "2" });
        var plan = PlanJson(false,
            """{ "create": "author", "key": "one", "fields": { "name": "One" } }""",
            """{ "create": "author", "key": "two", "fields": { "name": "Two" } }""",
            """{ "create": "author", "key": "three", "fields": { "name": "Three" } }""");
        var reply = await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() });
        reply.Expect(HttpStatusCode.BadRequest);
        Assert.Equal("usage", (string?)reply.Json["code"]);
        Assert.Equal("tooComplex", (string?)reply.Json["reason"]);
        Assert.Contains("CheckStepLimit", reply.Json.ToJsonString(), StringComparison.Ordinal);
    }

    private static async Task<(long Work, int Problems)> MeasureProblemsAsync(AroniaTestHost host, int count)
    {
        var steps = string.Join(",", Enumerable.Range(0, count).Select(i =>
            $$"""{ "create": "author", "key": "p{{i}}", "fields": { "nope": 1 } }"""));
        var plan = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": [ {{steps}} ] }""")!;
        var document = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        var result = await host.ExecuteAsync(new CheckPlan { Plan = document });
        Assert.Equal(count, result.ProblemCount);
        return (result.Work, result.ProblemCount);
    }

    [Fact]
    public async Task Many_problems_cost_about_four_times_as_much_for_four_times_the_steps()
    {
        await using var host = await StartAsync();
        var small = await MeasureProblemsAsync(host, 2_000);
        var large = await MeasureProblemsAsync(host, 8_000);
        var ratio = (double)large.Work / small.Work;
        Assert.InRange(ratio, 3.0, 5.2);
    }

    private static async Task<long> MeasureLinksAsync(AroniaTestHost host, int count)
    {
        var steps = new List<string>();
        for (var i = 0; i < count; i++)
        {
            steps.Add($$"""{ "create": "author", "key": "t{{i}}", "fields": { "name": "Target {{i}}" } }""");
        }
        for (var i = 0; i < count; i++)
        {
            steps.Add($$"""{ "create": "landingPage", "key": "l{{i}}", "site": "main", "fields": { "slug": "link-{{i}}", "heading": "Link {{i}}", "publishedOn": "2027-03-01", "body": { "$markdown": "[target](aronia:$t{{i}})" } } }""");
        }
        var plan = PlanJson(false, [.. steps]);
        var document = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        var result = await host.ExecuteAsync(new CheckPlan { Plan = document });
        Assert.True(result.Valid, string.Join("; ", result.Problems.Take(3).Select(p => p.Message)));
        return result.Work;
    }

    [Fact]
    public async Task Many_links_cost_about_four_times_as_much_for_four_times_the_steps()
    {
        await using var host = await StartAsync();
        var small = await MeasureLinksAsync(host, 250);
        var large = await MeasureLinksAsync(host, 1_000);
        var ratio = (double)large / small;
        Assert.InRange(ratio, 3.0, 5.5);
    }


    private static async Task<long> MeasureUndefinedSetTargetsAsync(AroniaTestHost host, int count)
    {
        var steps = new List<PlanStep>(count);
        for (var i = 0; i < count; i++)
        {
            steps.Add(new PlanStep
            {
                Set = new JsonObject { ["$key"] = $"u{i}" },
                Fields = new JsonObject { ["bio"] = "x" },
            });
        }
        var result = await host.ExecuteAsync(new CheckPlan { Plan = new PlanDocument { Namespace = Seed, Steps = steps } });
        Assert.Equal(count, result.ProblemCount);
        Assert.Equal(0, result.UnresolvedKeyCount);
        return result.Work;
    }

    [Fact]
    public async Task Undefined_set_targets_cost_about_four_times_as_much_for_four_times_the_steps()
    {
        await using var host = await StartAsync();
        var small = await MeasureUndefinedSetTargetsAsync(host, 12_500);
        var large = await MeasureUndefinedSetTargetsAsync(host, 50_000);
        var ratio = (double)large / small;
        Assert.InRange(ratio, 3.0, 5.5);
    }

    private static async Task<long> MeasureMixedProblemsAndKeysAsync(AroniaTestHost host, int count)
    {
        var steps = new List<PlanStep>(count);
        for (var i = 0; i < count; i++)
        {
            steps.Add(i % 2 == 0
                ? new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["nope"] = 1 } }
                : new PlanStep { Create = "nope", Key = $"x{i}", Fields = new JsonObject { ["author"] = new JsonObject { ["$key"] = $"u{i}" } } });
        }
        var result = await host.ExecuteAsync(new CheckPlan { Plan = new PlanDocument { Namespace = Seed, Steps = steps } });
        Assert.Equal(count, result.ProblemCount);
        Assert.Equal(count / 2, result.UnresolvedKeyCount);
        return result.Work;
    }

    [Fact]
    public async Task Mixed_problems_and_undefined_keys_cost_about_four_times_as_much_for_four_times_the_steps()
    {
        await using var host = await StartAsync();
        var small = await MeasureMixedProblemsAndKeysAsync(host, 7_500);
        var large = await MeasureMixedProblemsAndKeysAsync(host, 30_000);
        var ratio = (double)large / small;
        Assert.InRange(ratio, 3.0, 5.5);
    }


    [Fact]
    public async Task Hidden_entries_in_a_named_changeset_answer_as_missing_ones()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Roles:mainReader:0"] = "content.read",
                ["Aronia:Access:Grants:main-reader@example.com:Roles:0"] = "mainReader",
                ["Aronia:Access:Grants:main-reader@example.com:Site"] = "main",
            });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("root", "Root", author));
        async Task<string> Doc(string slug) => await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: root));
        var edited = await Doc("hidden-edit");
        var deleted = await Doc("hidden-del");
        var unpublished = await Doc("hidden-unpub");
        var csEdit = await ApplySetupAsync(host, false, $$"""{ "set": "{{edited}}", "fields": { "heading": "Edited" } }""");
        var csDel = await ApplySetupAsync(host, false, $$"""{ "delete": "{{deleted}}" }""");
        var csUnpub = await ApplySetupAsync(host, false, $$"""{ "unpublish": "{{unpublished}}" }""");
        const string hiddenCreatedKey = "hidden-created";
        var csCreate = (await host.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(
            PlanJson(false, $$"""{ "create": "article", "key": "{{hiddenCreatedKey}}", "site": "docs", "parent": "{{root}}", "fields": { "slug": "hidden-created", "heading": "H", "publishedOn": "2027-03-01", "author": { "id": "{{author}}" } } }""").ToJsonString(),
            Aronia.Json.AroniaJson.Options)!)).Changeset!.Value;
        var created = EntryId(hiddenCreatedKey);

        var token = await host.Services.IssueUserTokenAsync("main-reader@example.com", "Main reader", ["admin"], TestContext.Current.CancellationToken);

        async Task<JsonObject> CheckAsReader(JsonNode plan)
        {
            using var client = host.CreateAuthoringClient(token);
            return (await client.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        }

        var cases = new[]
        {
            (csEdit, edited), (csDel, deleted), (csUnpub, unpublished), (csCreate, created),
        };
        foreach (var (cs, hiddenId) in cases)
        {
            foreach (var step in new[]
            {
                $$"""{ "delete": "{{hiddenId}}" }""",
                $$"""{ "unpublish": "{{hiddenId}}" }""",
                $$"""{ "set": "{{hiddenId}}", "fields": { "summary": "s" } }""",
                $$"""{ "create": "article", "id": "{{hiddenId}}", "site": "docs", "parent": "{{root}}", "fields": { "slug": "hidden-upsert", "heading": "H", "publishedOn": "2027-03-01", "author": { "id": "{{author}}" } } }""",
            })
            {
                var missing = Guid.NewGuid().ToString();
                var hiddenPlan = PlanIn(cs, false, step);
                var missingPlan = PlanIn(cs, false, step.Replace(hiddenId, missing, StringComparison.Ordinal));
                var hiddenAnswer = (await CheckAsReader(hiddenPlan)).ToJsonString().Replace(hiddenId, "<target>", StringComparison.Ordinal);
                var missingAnswer = (await CheckAsReader(missingPlan)).ToJsonString().Replace(missing, "<target>", StringComparison.Ordinal);
                Assert.Equal(missingAnswer, hiddenAnswer);
            }
        }
    }

    [Fact]
    public async Task Unpublishing_one_locale_allows_invariant_writes_like_apply()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("root-locale", "Root", author));
        var doc = await Entries.CreateAndPublishAsync(host, Entries.Article("doc-locale", "Doc", author, parent: root));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["slug"] = "root-locale", ["heading"] = "Rot" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{doc}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["slug"] = "dok-locale", ["heading"] = "Dok" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{doc}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        async Task Agree(JsonNode plan, bool valid)
        {
            var check = await CheckAsync(host, plan);
            Assert.Equal(valid, (bool)check["valid"]!);
            var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
            Assert.Equal(valid, apply.Status is HttpStatusCode.OK or HttpStatusCode.Created);
            if (!valid)
            {
                var checkProblem = check["problems"]!.AsArray().Any(p => (string?)p!["code"] == "usage" && (string?)p!["reason"] == "badInput");
                Assert.True(checkProblem, check.ToJsonString());
                Assert.Equal("usage/badInput", (string?)apply.Json["code"] + "/" + (string?)apply.Json["reason"]);
            }
        }

        // In one plan: take one variant down, then write only invariant fields.
        await Agree(PlanJson(false,
            $$"""{ "unpublish": "{{doc}}", "locale": "nb" }""",
            $$"""{ "set": "{{doc}}", "fields": { "publishedOn": "2028-01-01" } }"""), true);
        // A localized write to the locale taken down is refused by both.
        await Agree(PlanJson(false,
            $$"""{ "unpublish": "{{doc}}", "locale": "nb" }""",
            $$"""{ "set": "{{doc}}", "locale": "nb", "fields": { "heading": "No" } }"""), false);

        // In a named changeset that already unpublishes the locale: set and upsert of invariant fields are accepted.
        var cs = await ApplySetupAsync(host, false, $$"""{ "unpublish": "{{doc}}", "locale": "nb" }""");
        await Agree(PlanIn(cs, false, $$"""{ "set": "{{doc}}", "fields": { "publishedOn": "2028-01-01" } }"""), true);
        await Agree(PlanIn(cs, false, $$"""{ "create": "article", "id": "{{doc}}", "site": "docs", "fields": { "publishedOn": "2028-01-01" } }"""), true);
        await Agree(PlanIn(cs, false, $$"""{ "create": "article", "id": "{{doc}}", "site": "docs", "locale": "nb", "fields": { "heading": "No" } }"""), false);
    }



    private static JsonObject NotesInLocalesPlan(int notes, bool twoLocales)
    {
        var all = new JsonArray();
        for (var i = 0; i < notes; i++)
        {
            var sections = new JsonArray();
            for (var c = 0; c < 20; c++)
            {
                sections.Add(new JsonObject { ["type"] = "hero", ["key"] = $"c{c}", ["fields"] = new JsonObject { ["headline"] = "v" } });
            }
            all.Add(new JsonObject
            {
                ["create"] = "note", ["key"] = $"n{i}", ["locale"] = "en",
                ["fields"] = new JsonObject { ["heading"] = "H", ["sections"] = sections.DeepClone() },
            });
            if (twoLocales)
            {
                all.Add(new JsonObject
                {
                    ["create"] = "note", ["key"] = $"n{i}", ["locale"] = "nb",
                    ["fields"] = new JsonObject { ["heading"] = "H", ["sections"] = sections.DeepClone() },
                });
            }
            else
            {
                all.Add(new JsonObject
                {
                    ["set"] = new JsonObject { ["$key"] = $"n{i}" }, ["locale"] = "nb",
                    ["fields"] = new JsonObject { ["heading"] = "Nb" },
                });
            }
        }
        return JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": {{all.ToJsonString()}} }""")!.AsObject();
    }

    [Fact]
    public async Task Pages_listed_long_before_their_parents_are_refused_as_applying_refuses_them()
    {
        await using var host = await StartAsync();
        var steps = new JsonArray();
        for (var i = 103; i >= 0; i--)
        {
            var step = new JsonObject
            {
                ["create"] = "article", ["key"] = $"p{i}", ["site"] = "docs", ["locale"] = "en",
                ["fields"] = new JsonObject { ["slug"] = $"p{i}", ["heading"] = $"P{i}" },
            };
            if (i > 0)
            {
                step["parent"] = new JsonObject { ["$key"] = $"p{i - 1}" };
            }
            steps.Add((JsonNode)step);
        }
        var plan = new JsonObject { ["version"] = 1, ["namespace"] = Seed.ToString(), ["steps"] = steps };
        Assert.Equal("tooComplex", ApplyError(host, plan)?.Problem.Reason);
        var result = await CheckAsync(host, plan);
        Assert.False((bool)result["valid"]!);
        Assert.Contains(result["problems"]!.AsArray(), p => (string?)p!["reason"] == "tooComplex" && (int?)p["step"] == 0);
    }

    [Fact]
    public async Task Many_small_entries_with_invariant_components_fit_the_plan_budget()
    {
        await using var host = await StartAsync();
        // 5,000 notes in two locales with 20 invariant components each (10,000 steps) and 10,000 of them (20,000 steps):
        // the old fixed 1,000,000-node copy limit refused these; the budget is 1,000,000 plus 20 times the plan's nodes.
        foreach (var notes in new[] { 5_000, 10_000 })
        {
            var result = await host.ExecuteAsync(new CheckPlan
            {
                Plan = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(NotesInLocalesPlan(notes, twoLocales: true).ToJsonString(), Aronia.Json.AroniaJson.Options)!,
            });
            Assert.True(result.Valid, $"{notes}: {string.Join("; ", result.Problems.Take(3).Select(p => p.Message))}");
            Assert.Equal(0, result.ProblemCount);
        }
    }

    [Fact]
    public async Task Ten_thousand_notes_with_an_extra_locale_fit_the_plan_budget()
    {
        await using var host = await StartAsync();
        // 10,000 notes created in en whose nb heading is then set: 20,000 steps.
        var last = await host.ExecuteAsync(new CheckPlan
        {
            Plan = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(NotesInLocalesPlan(10_000, twoLocales: false).ToJsonString(), Aronia.Json.AroniaJson.Options)!,
        });
        Assert.True(last.Valid, string.Join("; ", last.Problems.Take(3).Select(p => p.Message)));
        Assert.Equal(0, last.ProblemCount);
    }

    [Fact]
    public async Task Empty_check_ignores_stored_content_and_a_seed_applies_after_a_reset()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "publish": true,
              "steps": [
                { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } },
                { "create": "landingPage", "key": "home", "site": "main", "fields": { "slug": "home", "heading": "Home", "publishedOn": "2027-03-01" } },
                { "create": "article", "key": "post", "site": "main", "parent": { "$key": "home" }, "locale": "en",
                  "fields": { "slug": "post", "heading": "Post", "publishedOn": "2027-03-01", "author": { "$key": "kari" } } }
              ] }
            """)!;
        var applied = await host.ApplyAsync(Document(plan));
        Assert.True(applied.Published);
        await host.ExecuteAsync(new Operations.Entries.DeleteEntry { Entry = new Content.EntryRef(Guid.Parse(EntryId("post"))) });

        var normal = await CheckAsync(host, plan);
        Assert.False((bool)normal["valid"]!);
        Assert.Contains(normal["problems"]!.AsArray(), p => (string?)p!["code"] == "not_found" && (string?)p["reason"] == "entry");

        var empty = await CheckEmptyAsync(host, plan);
        Assert.True((bool)empty["valid"]!, empty.ToJsonString());
        Assert.Equal(0, (int)empty["problemCount"]!);
        Assert.Empty(empty["unresolvedKeys"]!.AsArray());
        var notChecked = empty["notChecked"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Contains(notChecked, n => n.Contains("routes", StringComparison.Ordinal));
        Assert.Contains(notChecked, n => n.Contains("between the plan's own entries", StringComparison.Ordinal));
        Assert.Contains(notChecked, n => n.Contains("approvals", StringComparison.Ordinal));
        Assert.Contains(notChecked, n => n.Contains("blobs", StringComparison.Ordinal));
        Assert.Contains(notChecked, n => n.Contains("unfinished runs", StringComparison.Ordinal));
        Assert.DoesNotContain(notChecked, n => n.Contains("stored fields", StringComparison.Ordinal));
        Assert.DoesNotContain(notChecked, n => n.Contains("published content", StringComparison.Ordinal));
        Assert.DoesNotContain(notChecked, n => n.Contains("changesets", StringComparison.Ordinal));

        await host.ExecuteAsync(new Operations.ResetContent());
        var again = await host.ApplyAsync(Document(plan));
        Assert.True(again.Published);
        var page = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/post", TestContext.Current.CancellationToken))!;
        Assert.Equal("Post", (string?)page["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Empty_check_reports_a_stored_entry_the_plan_does_not_make_in_every_place()
    {
        await using var host = await StartAsync();
        var storedId = EntryId("stored");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["id"] = storedId,
            ["fields"] = new JsonObject { ["name"] = "Stored" },
        });

        foreach (var byKey in new[] { true, false })
        {
            JsonNode Target() => byKey ? new JsonObject { ["$key"] = "stored" } : JsonValue.Create(storedId);
            JsonNode FieldRef() => byKey ? new JsonObject { ["$key"] = "stored" } : new JsonObject { ["id"] = storedId };
            JsonObject MakePlan(params JsonObject[] steps) => new()
            {
                ["version"] = 1,
                ["namespace"] = Seed.ToString(),
                ["publish"] = false,
                ["steps"] = new JsonArray([.. steps.Select(s => (JsonNode)s)]),
            };
            JsonObject LandingFields(string slug) => new()
            {
                ["slug"] = slug,
                ["heading"] = "Page",
                ["publishedOn"] = "2027-03-01",
            };
            var cases = new List<(string Name, Func<JsonObject> Plan, string Path, string Code, string Reason, bool Prefix)>
            {
                ("set", () => MakePlan(new JsonObject { ["set"] = Target().DeepClone(), ["fields"] = new JsonObject { ["bio"] = "x" } }), "/steps/0/set", "not_found", "entry", false),
                ("move", () => MakePlan(new JsonObject { ["move"] = Target().DeepClone() }), "/steps/0/move", "not_found", "entry", false),
                ("delete", () => MakePlan(new JsonObject { ["delete"] = Target().DeepClone() }), "/steps/0/delete", "not_found", "entry", false),
                ("unpublish", () => MakePlan(new JsonObject { ["unpublish"] = Target().DeepClone() }), "/steps/0/unpublish", "not_found", "entry", false),
                ("parent", () => MakePlan(new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "child", ["site"] = "main", ["parent"] = Target().DeepClone(), ["fields"] = LandingFields("child"),
                }), "/steps/0/parent", "not_found", "entry", false),
                ("after", () => MakePlan(new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "child", ["site"] = "main", ["after"] = Target().DeepClone(), ["fields"] = LandingFields("child"),
                }), "/steps/0/after", "not_found", "entry", false),
                ("before", () => MakePlan(new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "child", ["site"] = "main", ["before"] = Target().DeepClone(), ["fields"] = LandingFields("child"),
                }), "/steps/0/before", "not_found", "entry", false),
                ("field", () => MakePlan(
                    new JsonObject { ["create"] = "landingPage", ["key"] = "home", ["site"] = "main", ["fields"] = LandingFields("home") },
                    new JsonObject
                    {
                        ["create"] = "article", ["key"] = "post", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "home" }, ["locale"] = "en",
                        ["fields"] = new JsonObject
                        {
                            ["slug"] = "post", ["heading"] = "Post", ["publishedOn"] = "2027-03-01", ["author"] = FieldRef().DeepClone(),
                        },
                    }), "/steps/1/fields/author", "validation", "fieldInvalid", true),
                ("a Markdown link", () =>
                {
                    var fields = LandingFields("home");
                    fields["body"] = new JsonObject { ["$markdown"] = byKey ? "[link](aronia:$stored)" : $"[link](aronia:{storedId})" };
                    return MakePlan(new JsonObject { ["create"] = "landingPage", ["key"] = "home", ["site"] = "main", ["fields"] = fields });
                }, "/steps/0/fields/body", "validation", "fieldInvalid", true),
                ("mode update", () =>
                {
                    var step = new JsonObject { ["create"] = "author", ["mode"] = "update", ["fields"] = new JsonObject { ["name"] = "New" } };
                    if (byKey)
                    {
                        step["key"] = "stored";
                    }
                    else
                    {
                        step["id"] = storedId;
                    }
                    return MakePlan(step);
                }, "/steps/0/create", "not_found", "entry", false),
            };
            foreach (var c in cases)
            {
                var result = await CheckEmptyAsync(host, c.Plan());
                Assert.False((bool)result["valid"]!, $"{c.Name} ({byKey}): {result.ToJsonString()}");
                Assert.Contains(result["problems"]!.AsArray(), p =>
                {
                    var path = (string?)p!["path"] ?? "";
                    return (c.Prefix ? path.StartsWith(c.Path, StringComparison.Ordinal) : path == c.Path)
                        && (string?)p["code"] == c.Code && (string?)p["reason"] == c.Reason;
                });
                Assert.Empty(result["unresolvedKeys"]!.AsArray());
                Assert.Equal(0, (int)result["unresolvedKeyCount"]!);
            }
        }
    }

    [Fact]
    public async Task Empty_check_reports_unknown_targets_that_applying_never_looks_up()
    {
        await using var host = await StartAsync();
        foreach (var byKey in new[] { true, false })
        {
            JsonNode target = byKey ? new JsonObject { ["$key"] = "missing" } : JsonValue.Create(Guid.NewGuid().ToString());
            var set = PlanJson(false, $$"""{ "set": {{target.ToJsonString()}} }""");
            var setResult = await CheckEmptyAsync(host, set);
            Assert.False((bool)setResult["valid"]!);
            Assert.Contains(setResult["problems"]!.AsArray(), p => (string?)p!["path"] == "/steps/0/set" && (string?)p["code"] == "not_found" && (string?)p["reason"] == "entry");
            Assert.Empty(setResult["unresolvedKeys"]!.AsArray());
        }
        var repeated = PlanJson(false,
            """{ "create": "landingPage", "key": "page", "site": "main", "fields": { "slug": "page", "heading": "Page", "publishedOn": "2027-03-01" } }""",
            """{ "create": "landingPage", "key": "page", "site": "main", "parent": { "$key": "missing" }, "fields": { "slug": "page", "heading": "Page", "publishedOn": "2027-03-01" } }""");
        // The normal check doesn't look at the parent of an entry that already exists, but an empty check must.
        Assert.True((bool)(await CheckAsync(host, repeated))["valid"]!);
        var repeatedResult = await CheckEmptyAsync(host, repeated);
        Assert.False((bool)repeatedResult["valid"]!);
        Assert.Contains(repeatedResult["problems"]!.AsArray(), p => (int?)p!["step"] == 1 && (string?)p["path"] == "/steps/1/parent" && (string?)p["reason"] == "entry");
        Assert.Empty(repeatedResult["unresolvedKeys"]!.AsArray());
    }

    [Fact]
    public async Task Empty_check_allows_create_on_a_stored_id_and_another_type_under_the_same_key()
    {
        await using var host = await StartAsync();
        var storedId = EntryId("stored");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["id"] = storedId,
            ["fields"] = new JsonObject { ["name"] = "Stored" },
        });
        var createOnStoredId = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
              { "create": "author", "id": "{{storedId}}", "mode": "create", "fields": { "name": "New" } }
            ] }
            """)!;
        Assert.False((bool)(await CheckAsync(host, createOnStoredId))["valid"]!);
        Assert.True((bool)(await CheckEmptyAsync(host, createOnStoredId))["valid"]!);

        var sameKey = EntryId("same");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "tag",
            ["id"] = sameKey,
            ["fields"] = new JsonObject { ["label"] = "Tag" },
        });
        var otherType = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
              { "create": "author", "key": "same", "fields": { "name": "Same" } }
            ] }
            """)!;
        Assert.False((bool)(await CheckAsync(host, otherType))["valid"]!);
        Assert.True((bool)(await CheckEmptyAsync(host, otherType))["valid"]!);
    }

    [Fact]
    public async Task Empty_check_reports_a_parent_given_by_path_as_no_route()
    {
        await using var host = await StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var fresh = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
              { "create": "landingPage", "key": "child", "site": "main", "parent": { "path": "/home" },
                "fields": { "slug": "child", "heading": "Child", "publishedOn": "2027-03-01" } }
            ] }
            """)!;
        var freshResult = await CheckEmptyAsync(host, fresh);
        Assert.False((bool)freshResult["valid"]!);
        Assert.Contains(freshResult["problems"]!.AsArray(), p => (string?)p!["path"] == "/steps/0/parent" && (string?)p["code"] == "not_found" && (string?)p["reason"] == "route");

        var move = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Seed.ToString(),
            ["steps"] = new JsonArray(
                new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "page", ["site"] = "main",
                    ["fields"] = new JsonObject { ["slug"] = "page", ["heading"] = "Page", ["publishedOn"] = "2027-03-01" },
                },
                new JsonObject { ["move"] = new JsonObject { ["$key"] = "page" }, ["parent"] = new JsonObject { ["path"] = "/home" } }),
        };
        var moveResult = await CheckEmptyAsync(host, move);
        Assert.False((bool)moveResult["valid"]!);
        Assert.Contains(moveResult["problems"]!.AsArray(), p => (int?)p!["step"] == 1 && (string?)p["path"] == "/steps/1/parent" && (string?)p["code"] == "not_found" && (string?)p["reason"] == "route");
    }

    [Fact]
    public async Task Empty_check_ignores_a_named_changesets_state_and_visibility()
    {
        await using var host = await StartAsync();
        var published = await ApplySetupAsync(host, true, """{ "create": "author", "key": "pub", "fields": { "name": "Pub" } }""");
        var drafting = await OpenChangesetAsync(host, "drafting", "author", """{ "name": "Draft" }""");
        foreach (var changeset in new[] { published, drafting })
        {
            var plan = PlanIn(changeset, false, """{ "create": "author", "key": "seed", "fields": { "name": "Seed" } }""");
            var result = await CheckEmptyAsync(host, plan);
            Assert.True((bool)result["valid"]!, result.ToJsonString());
            Assert.DoesNotContain(result["problems"]!.AsArray(), p => (string?)p!["reason"] == "changeset");
        }

        await using var restricted = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Roles:mainReader:0"] = "content.read",
                ["Aronia:Access:Grants:main-reader@example.com:Roles:0"] = "mainReader",
                ["Aronia:Access:Grants:main-reader@example.com:Site"] = "main",
            });
        var docsAuthor = await Entries.CreateAndPublishAsync(restricted, Entries.Author("Docs"));
        var hidden = await ApplySetupAsync(restricted, false, $$"""
            { "create": "article", "key": "hidden-page", "site": "docs",
              "fields": { "slug": "hidden-page", "heading": "Hidden", "publishedOn": "2027-03-01", "author": { "id": "{{docsAuthor}}" } } }
            """);
        var token = await restricted.Services.IssueUserTokenAsync("main-reader@example.com", "Main reader", ["admin"], TestContext.Current.CancellationToken);
        var hiddenPlan = PlanIn(hidden, false, """{ "create": "author", "key": "seed", "fields": { "name": "Seed" } }""");
        var normal = await CheckAsync(restricted, hiddenPlan, token);
        Assert.Contains(normal["problems"]!.AsArray(), p => (string?)p!["path"] == "/changeset/id" && (string?)p["reason"] == "changeset");
        var empty = await CheckEmptyAsync(restricted, hiddenPlan, token);
        Assert.True((bool)empty["valid"]!, empty.ToJsonString());
    }

    [Fact]
    public async Task Empty_check_keeps_a_set_before_a_create_and_repeated_steps_valid()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "steps": [
              { "set": { "$key": "a" }, "fields": { "bio": "Early bio" } },
              { "create": "author", "key": "a", "fields": { "name": "A" } },
              { "create": "author", "key": "b", "fields": { "name": "B" } },
              { "set": { "$key": "b" }, "fields": { "bio": "Later bio" } }
            ] }
            """)!;
        var result = await CheckEmptyAsync(host, plan);
        Assert.True((bool)result["valid"]!, result.ToJsonString());
        Assert.Equal(0, (int)result["problemCount"]!);
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
        Assert.Equal(HttpStatusCode.OK, apply.Status);
    }
}
