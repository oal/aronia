using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a plan's steps take as free JSON (docs/spec/08-agents.md#plans): a value of the wrong type is refused with the step
/// and a pointer to it.
/// </summary>
public sealed class PlanInputTests
{
    private static Task<AroniaTestHost> StartAsync(bool inChunks = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: inChunks ? new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "1", ["Aronia:Plans:ChunkSize"] = "1" } : null);

    private static JsonObject Plan(JsonArray steps) => new()
    {
        ["plan"] = new JsonObject { ["version"] = 1, ["namespace"] = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", ["changeset"] = new JsonObject { ["title"] = "Planned" }, ["steps"] = steps },
    };

    private static JsonObject Page(string key, string site = "main", JsonNode? parent = null)
    {
        var step = new JsonObject
        {
            ["create"] = "landingPage",
            ["key"] = key,
            ["site"] = site,
            ["fields"] = new JsonObject { ["slug"] = key, ["heading"] = key, ["publishedOn"] = "2027-03-01" },
        };
        if (parent is not null)
        {
            step["parent"] = parent;
        }
        return step;
    }

    private static string Name(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        _ => value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.Number => "integer",
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
            _ => "string",
        },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_value_of_the_wrong_type_in_a_step_is_refused_with_a_pointer_to_it(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "main", parent: home));

        // The step holding each place, the pointer under the step, what is put there and what it should be.
        var cases = new List<(string Pointer, JsonNode? Value, string Expected, Func<JsonNode?, JsonObject> Step)>();
        JsonNode?[] notTargets = [5, true, new JsonArray("a")];
        JsonNode?[] notTexts = [5, false, new JsonObject(), new JsonArray(), null];
        foreach (var (name, step) in new (string, Func<JsonNode?, JsonObject>)[]
        {
            ("set", v => new() { ["set"] = v, ["fields"] = new JsonObject { ["heading"] = "x" } }),
            ("move", v => new() { ["move"] = v }),
            ("delete", v => new() { ["delete"] = v }),
            ("unpublish", v => new() { ["unpublish"] = v }),
            ("parent", v => new() { ["move"] = page, ["parent"] = v }),
            ("after", v => new() { ["move"] = page, ["after"] = v }),
            ("before", v => new() { ["move"] = page, ["before"] = v }),
        })
        {
            cases.AddRange(notTargets.Select(value => ($"/{name}", value, "string or object", step)));
            string[] properties = name == "parent" ? ["$key", "id", "path"] : ["$key", "id"];
            foreach (var property in properties)
            {
                cases.AddRange(notTexts.Select(value => ($"/{name}/{property}", value, "string", (Func<JsonNode?, JsonObject>)(v => step(new JsonObject { [property] = v })))));
            }
        }
        // Null is the locale left out.
        cases.AddRange(notTexts.Where(v => v is not null).Select(value =>
            ("/parent/locale", value, "string", (Func<JsonNode?, JsonObject>)(v => new() { ["move"] = page, ["parent"] = new JsonObject { ["path"] = "/", ["locale"] = v } }))));

        var wrong = new List<string>();
        foreach (var (pointer, value, expected, make) in cases)
        {
            // In chunks the step under test is in the second.
            JsonArray Steps() => inChunks ? [Page("first"), make(value?.DeepClone())] : [make(value?.DeepClone())];
            var at = $"/plan/steps/{(inChunks ? 1 : 0)}{pointer}";
            var label = $"{pointer} = {value?.ToJsonString() ?? "null"}";
            var said = $"must be {expected}, not {Name(value)}";
            // A plan in chunks can't be dry-run.
            foreach (var path in inChunks ? new[] { "plans/apply" } : ["plans/apply?dryRun=true", "plans/apply"])
            {
                var reply = await host.Authoring.PostJson(path, Plan(Steps()));
                if (reply.Status != HttpStatusCode.BadRequest || (string?)reply.Json["reason"] != "badInput"
                    || (string?)reply.Json["errors"]?[0]?["pointer"] != at || (string?)reply.Json["errors"]?[0]?["message"] is not { } message || !message.EndsWith(said, StringComparison.Ordinal)
                    || !message.StartsWith($"Step {(inChunks ? 1 : 0)}'s ", StringComparison.Ordinal))
                {
                    wrong.Add($"{label}, {path}: {(int)reply.Status} {reply.Json.ToJsonString()}");
                }
            }
            var check = (await host.Authoring.PostJson("plans/check", Plan(Steps()))).Expect(HttpStatusCode.OK).Json;
            var problems = check["problems"]!.AsArray().Where(p => ((string)p!["path"]!).StartsWith($"/steps/{(inChunks ? 1 : 0)}", StringComparison.Ordinal)).ToList();
            if (problems.Count != 1 || (string?)problems[0]!["path"] != at["/plan".Length..] || !((string)problems[0]!["message"]!).EndsWith(said, StringComparison.Ordinal))
            {
                wrong.Add($"{label}, check: {check["problems"]!.ToJsonString()}");
            }
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count}: " + string.Join(Environment.NewLine, wrong.Take(20)));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("""["x"]""")]
    [InlineData("{}")]
    [InlineData("""{ "id": 5 }""")]
    [InlineData("""{ "id": true }""")]
    [InlineData("""{ "id": {} }""")]
    [InlineData("""{ "id": [] }""")]
    [InlineData("""{ "id": null }""")]
    [InlineData("null")]
    public async Task An_anchor_of_the_wrong_type_is_the_fields_problem(string json)
    {
        await using var host = await StartAsync();
        var step = new JsonObject
        {
            ["create"] = "product",
            ["key"] = "p",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["name"] = "P", ["slug"] = "p", ["category"] = JsonNode.Parse(json) },
        };
        foreach (var path in new[] { "plans/apply?dryRun=true", "plans/apply" })
        {
            var reply = await host.Authoring.PostJson(path, Plan([step.DeepClone()]));
            Assert.True((int)reply.Status < 500, $"{(int)reply.Status} {reply.Json.ToJsonString()}");
            // The same as entries.create says of the value.
            var created = await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "product", ["site"] = "main", ["fields"] = step["fields"]!.DeepClone() });
            Assert.Equal((int)created.Status / 100, (int)reply.Status / 100);
            Assert.Equal((string?)created.Json["reason"], (string?)reply.Json["reason"]);
        }
        (await host.Authoring.PostJson("plans/check", Plan([step.DeepClone()]))).Expect(HttpStatusCode.OK);
    }
}
