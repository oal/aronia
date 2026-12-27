using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Plans;
using Aronia.Operations.Runs;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a plan's steps take as free JSON (docs/spec/08-agents.md#plans): a value of the wrong type is refused with the step
/// and a pointer to it, and a <c>move</c> step's <c>site</c> is the moved page's.
/// </summary>
public sealed class PlanInputTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task A_set_step_before_its_create_step_applies_to_the_entry_made_first(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var plan = Plan([
            new JsonObject { ["set"] = new JsonObject { ["$key"] = "kari" }, ["fields"] = new JsonObject { ["name"] = "Named", ["bio"] = "One" } },
            new JsonObject { ["set"] = new JsonObject { ["$key"] = "ola" }, ["fields"] = new JsonObject { ["name"] = "Set" } },
            new JsonObject { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = "Kari", ["bio"] = "Two" } },
            new JsonObject { ["create"] = "author", ["key"] = "ola", ["fields"] = new JsonObject { ["name"] = "Ola" } },
        ]);
        plan["plan"]!["publish"] = true;

        var reply = await host.Authoring.PostJson("plans/apply", plan);
        if (inChunks)
        {
            Assert.Equal(HttpStatusCode.Accepted, reply.Status);
            await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
            var run = (await host.Authoring.GetJson($"runs/{reply.Json["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("succeeded", (string?)run["state"]);
        }
        else
        {
            reply.Expect(HttpStatusCode.OK);
        }

        var kari = DeterministicId.Create(Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"), "kari");
        var ola = DeterministicId.Create(Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"), "ola");
        var kariFields = (await host.Authoring.GetJson($"entries/{kari}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Kari", (string?)kariFields["name"]);
        Assert.Equal("Two", (string?)kariFields["bio"]);
        Assert.Equal("Ola", (string?)(await host.Authoring.GetJson($"entries/{ola}")).Expect(HttpStatusCode.OK).Json["fields"]!["name"]);
    }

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_parent_path_and_a_directive_for_all_of_a_steps_fields_are_refused(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "main", parent: home));
        var sha = new string('a', 64);

        var cases = new List<(string Pointer, JsonObject Step)>
        {
            ("/parent/path", new() { ["move"] = page, ["parent"] = new JsonObject { ["path"] = "" } }),
            ("/parent/path", Page("made", parent: new JsonObject { ["path"] = "" })),
        };
        foreach (var (name, value) in new (string, JsonNode)[]
        {
            ("$key", "x"), ("$markdown", "x"), ("$html", "x"), ("$asset", new JsonObject { ["sha256"] = sha, ["name"] = "a.png" }), ("$other", 5),
        })
        {
            JsonObject Fields() => new() { [name] = value.DeepClone() };
            cases.Add(($"/fields/{name}", new() { ["set"] = page, ["fields"] = Fields() }));
            cases.Add(($"/fields/{name}", new() { ["create"] = "landingPage", ["key"] = "made", ["site"] = "main", ["fields"] = Fields() }));
            cases.Add(($"/fields/{name}", new() { ["move"] = page, ["fields"] = Fields() }));
            cases.Add(($"/fields/{name}", new() { ["delete"] = page, ["fields"] = Fields() }));
        }

        var wrong = new List<string>();
        var index = inChunks ? 1 : 0;
        foreach (var (pointer, step) in cases)
        {
            JsonArray Steps() => inChunks ? [Page("first"), step.DeepClone()] : [step.DeepClone()];
            foreach (var path in inChunks ? new[] { "plans/apply" } : ["plans/apply?dryRun=true", "plans/apply"])
            {
                var reply = await host.Authoring.PostJson(path, Plan(Steps()));
                if (reply.Status != HttpStatusCode.BadRequest || (string?)reply.Json["errors"]?[0]?["pointer"] != $"/plan/steps/{index}{pointer}")
                {
                    wrong.Add($"{step.ToJsonString()}, {path}: {(int)reply.Status} {reply.Json.ToJsonString()}");
                }
            }
            var check = (await host.Authoring.PostJson("plans/check", Plan(Steps()))).Expect(HttpStatusCode.OK).Json;
            if (check["problems"]!.AsArray().Count(p => (string?)p!["path"] == $"/steps/{index}{pointer}") != 1)
            {
                wrong.Add($"{step.ToJsonString()}, check: {check["problems"]!.ToJsonString()}");
            }
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count}: " + string.Join(Environment.NewLine, wrong.Take(20)));
    }

    [Fact]
    public async Task A_refusal_quotes_no_more_than_the_start_of_a_long_text()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "main", parent: home));
        var text = new string('x', 100_000);
        foreach (var step in new JsonObject[]
        {
            new() { ["move"] = page, ["site"] = text },
            Page("made", site: text),
            new() { ["move"] = page, ["parent"] = new JsonObject { ["path"] = "/" + text } },
            new() { ["move"] = page, ["parent"] = new JsonObject { ["path"] = "/", ["locale"] = text } },
            new() { ["move"] = page, ["parent"] = new JsonObject { ["id"] = text } },
            new() { ["move"] = page, ["parent"] = new JsonObject { [text] = "x" } },
            new() { ["delete"] = text },
            new() { ["set"] = page, ["fields"] = new JsonObject { ["$" + text] = "x" } },
        })
        {
            foreach (var path in new[] { "plans/apply?dryRun=true", "plans/apply", "plans/check" })
            {
                var reply = await host.Authoring.PostJson(path, Plan([step.DeepClone()]));
                Assert.True((int)reply.Status < 500, path);
                Assert.InRange(reply.Json.ToJsonString().Length, 1, 8_000);
            }
        }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_step_looks_its_parent_path_up_in_the_moved_pages_site(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var docsHome = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", site: "docs", parent: docsHome));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "docs", parent: docsHome));
        var mainHome = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("only-main", site: "main", parent: mainHome));

        async Task<string> RunAsync(JsonObject step)
        {
            JsonArray Steps() => inChunks ? [Page("first-" + Guid.NewGuid().ToString("n")), step.DeepClone()] : [step.DeepClone()];
            var reply = await host.Authoring.PostJson(inChunks ? "plans/apply" : "plans/apply?dryRun=true", Plan(Steps()));
            if (!inChunks)
            {
                return (int)reply.Status < 300 ? (string)reply.Json["steps"]![0]!["outcome"]! : $"{reply.Json["reason"]} {reply.Json["detail"]}";
            }
            if (reply.Status != HttpStatusCode.Accepted)
            {
                return $"{reply.Json["reason"]} {reply.Json["detail"]}";
            }
            await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
            var run = (await host.Authoring.GetJson($"runs/{reply.Json["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
            return (string)run["state"]! == "succeeded" ? "succeeded" : $"{run["problem"]!["reason"]} {run["problem"]!["detail"]}";
        }

        JsonObject Move(string? site, string path) =>
            new() { ["move"] = page, ["site"] = site, ["parent"] = new JsonObject { ["path"] = path, ["locale"] = "en" } };
        async Task SaysAsync(JsonObject step, string expected)
        {
            var said = await RunAsync(step);
            Assert.True(said.Contains(expected, StringComparison.Ordinal), $"{step.ToJsonString()}: {said}");
        }

        // Without a site: the page's own, though main is served first.
        await SaysAsync(Move(null, "/en/target"), inChunks ? "succeeded" : "moved");
        await SaysAsync(Move(null, "/en/only-main"), "in 'docs'");
        // An unknown site, with a path, an id or no parent.
        foreach (var step in new[]
        {
            Move("nope", "/en/target"),
            new JsonObject { ["move"] = page, ["site"] = "nope", ["parent"] = target },
            new JsonObject { ["move"] = page, ["site"] = "nope" },
        })
        {
            await SaysAsync(step, "badInput");
            await SaysAsync(step, "This host doesn't serve a site 'nope'.");
            var check = (await host.Authoring.PostJson("plans/check", Plan([step.DeepClone()]))).Expect(HttpStatusCode.OK).Json;
            var problem = Assert.Single(check["problems"]!.AsArray())!;
            Assert.Equal("/steps/0/site", (string?)problem["path"]);
            Assert.Equal("This host doesn't serve a site 'nope'.", (string?)problem["message"]);
        }
        // A site the host serves that isn't the page's.
        foreach (var step in new[]
        {
            Move("main", "/en/target"),
            new JsonObject { ["move"] = page, ["site"] = "main", ["parent"] = target },
            new JsonObject { ["move"] = page, ["site"] = "main" },
        })
        {
            await SaysAsync(step, "The page is in the site 'docs', not 'main'");
            var check = (await host.Authoring.PostJson("plans/check", Plan([step.DeepClone()]))).Expect(HttpStatusCode.OK).Json;
            var problem = Assert.Single(check["problems"]!.AsArray())!;
            Assert.Equal("/steps/0/site", (string?)problem["path"]);
            Assert.StartsWith("The page is in the site 'docs', not 'main'", (string?)problem["message"], StringComparison.Ordinal);
        }
        // The page's own site, named (in chunks it is there already).
        await SaysAsync(Move("docs", "/en/target"), inChunks ? "succeeded" : "moved");
    }

    [Fact]
    public async Task A_move_step_moves_pages_the_plan_and_its_changeset_made()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "docs"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", site: "docs", parent: home));
        var changeset = await Cs.CreateAsync(host);
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", site: "docs", parent: home).With("changeset", changeset));
        // A $key parent is a page an earlier apply published.
        var sections = Plan([Page("section", "docs", home)]);
        sections["plan"]!["publish"] = true;
        (await host.Authoring.PostJson("plans/apply", sections)).Expect(HttpStatusCode.OK);
        var plan = Plan(
        [
            Page("made", "docs", home),
            // Made in this plan, under a $key parent and under a path, without a site.
            new JsonObject { ["move"] = new JsonObject { ["$key"] = "made" }, ["parent"] = new JsonObject { ["$key"] = "section" } },
            new JsonObject { ["move"] = new JsonObject { ["$key"] = "made" }, ["parent"] = new JsonObject { ["path"] = "/en/target" } },
            // Only in the changeset, after the steps before it wrote.
            new JsonObject { ["move"] = drafted, ["parent"] = new JsonObject { ["path"] = "/en/target" } },
        ]);
        plan["plan"]!["changeset"] = new JsonObject { ["title"] = "Mine", ["id"] = changeset };

        var done = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(["created", "moved", "moved", "moved"], done["steps"]!.AsArray().Select(s => (string)s!["outcome"]!));
    }
}
