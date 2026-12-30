using System.Text.Json.Nodes;
#if ARONIA_CLI
using Aronia.Cli.Mcp;

namespace Aronia.Cli.Tests;
#else
using Aronia.AspNetCore;
using Aronia.Problems;

namespace Aronia.IntegrationTests;
#endif

/// <summary>
/// The agent tool contract's cases in tests/fixtures/agent-tools. This file is compiled into two suites: here it runs the
/// host's build of <c>AgentTools.Contract.cs</c> (the remote MCP server and the assistant), in Aronia.Cli.Tests the CLI's
/// (the stdio MCP server).
/// </summary>
public sealed class AgentToolContractTests
{
    private static readonly JsonNode Fixture = Expand(JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "agent-tools", "cases.json"))))!;

    public static TheoryData<string> Schemas => Names("schemas");
    public static TheoryData<string> Extras => Names("extras");
    public static TheoryData<string> Entries => Names("entries");
    public static TheoryData<string> Writes => Names("writes");
    public static TheoryData<string> Errors => Names("errors");

    [Theory]
    [MemberData(nameof(Schemas))]
    public void Defines_a_tool_from_its_operation(string name)
    {
        var item = Case("schemas", name);
        var before = item["input"]?.ToJsonString();
        var tool = (string)item["tool"]!;
        var defined = AgentTools.Define(tool, "A title", "A description", item["input"] as JsonObject, (bool)item["confirms"]!);
        Assert.Equal((tool, "A title", "A description"), (defined.Name, defined.Title, defined.Description));
        Same(item["schema"], defined.InputSchema);
        Assert.Equal(before, item["input"]?.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Extras))]
    public void Takes_a_tools_extras(string name)
    {
        var item = Case("extras", name);
        var input = item["input"]!.AsObject();
        if (item["refused"] is { } refused)
        {
            Assert.Equal(("usage", "badInput", (string?)refused["message"], (string?)refused["hint"]), Refusal(() => AgentTools.TakeExtras((string)item["tool"]!, input)));
            return;
        }
        var expected = item["extras"]!;
        Assert.Equal(
            new AgentTools.Extras((bool)expected["entry"]!, (bool)expected["full"]!, (string?)expected["select"], (bool)expected["diff"]!, (string?)expected["diffCursor"]),
            AgentTools.TakeExtras((string)item["tool"]!, input));
        Same(item["left"], input);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public void Shapes_an_entry_read(string name)
    {
        var item = Case("entries", name);
        Same(item["shaped"], AgentTools.ShapeEntry(item["data"]!.AsObject(), AgentTools.TakeExtras("get_entry", item["input"]!.AsObject())));
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public void Trims_a_writes_result(string name)
    {
        var item = Case("writes", name);
        Same(item["trimmed"], AgentTools.TrimWrite(item["data"]!.AsObject()));
    }

    [Theory]
    [MemberData(nameof(Errors))]
    public void Tells_a_problem(string name)
    {
        var item = Case("errors", name);
        var p = item["problem"]!;
        var problem = new AgentTools.ToolProblem((string)p["code"]!, (string?)p["reason"], (string)p["message"]!, (string?)p["hint"], p["fix"] as JsonObject)
        {
            Errors = [.. (p["errors"] as JsonArray ?? []).Select(e => new AgentTools.ToolProblemItem((string)e!["pointer"]!, (string)e["code"]!, (string)e["message"]!, (string?)e["entry"], (string?)e["locale"],
                (string?)e["detail"], (string?)e["hint"], e["title"] is JsonObject title ? new AgentTools.ToolTitle((string)title["en"]!, (string)title["nb"]!) : null))],
            Pages = p["pages"],
        };
        Same(new JsonObject { ["error"] = item["error"]!.DeepClone() }, AgentTools.Error(problem, (bool)item["withFix"]!));
    }

#if ARONIA_CLI
    private static (string, string?, string?, string?) Refusal(Action call)
    {
        var p = Assert.Throws<CliProblemException>(call).Problem;
        return (p.Code, p.Reason, p.Message, p.Hint);
    }

    [Fact]
    public void Tells_the_clis_own_problem_with_its_fix() =>
        Same(JsonNode.Parse("""{"error":{"code":"unauthenticated","reason":"notSignedIn","message":"m","hint":"h","fix":{"command":"aronia login"}}}"""),
            AgentTools.Error(new CliProblem("unauthenticated", "notSignedIn", "m", "h", CliProblem.Command("aronia login"), new JsonObject { ["status"] = 401 })));
#else
    private static (string, string?, string?, string?) Refusal(Action call)
    {
        var p = Assert.Throws<ProblemException>(call).Problem;
        return (p.Code.WireName(), p.Reason, p.Detail, p.Hint);
    }

    [Fact]
    public void Tells_the_hosts_problem_and_the_assistant_none_of_its_fix()
    {
        var entry = Guid.NewGuid();
        var problem = new Problem
        {
            Code = ProblemCode.NotFound,
            Reason = "r",
            Title = "The title",
            Hint = "h",
            Fix = new ProblemFix("entries.get", new JsonObject { ["changeset"] = "c1" }),
            Errors = [new ProblemError("/a", "c", "one") { Entry = entry, Locale = "nb" }],
            Extensions = new JsonObject { ["pages"] = new JsonArray("p1"), ["other"] = 1 },
        };
        var expected = JsonNode.Parse($$"""
            {"error":{"code":"not_found","reason":"r","message":"The title","hint":"h","fix":{"operation":"entries.get","input":{"changeset":"c1"} },
            "errors":[{"pointer":"/a","code":"c","message":"one","entry":"{{entry}}","locale":"nb"}],"pages":["p1"]} }
            """)!;
        Same(expected, AgentTools.Error(problem, withFix: true));

        expected["error"]!.AsObject().Remove("fix");
        var refused = Aronia.Assistant.AssistantTools.Problem(problem);
        Same(expected, JsonNode.Parse(refused.Content));
        Assert.Equal("r", refused.Reason);
    }
#endif

    /// <summary>The same JSON with its properties in the same order: a model's cached prefix is bytes.</summary>
    private static void Same(JsonNode? expected, JsonNode? actual) => Assert.Equal(expected?.ToJsonString(), actual?.ToJsonString());

    private static TheoryData<string> Names(string group) => [.. Fixture[group]!.AsArray().Select(c => (string)c!["name"]!)];

    private static JsonObject Case(string group, string name) => Fixture[group]!.AsArray().Single(c => (string)c!["name"]! == name)!.DeepClone().AsObject();

    /// <summary>Writes out <c>{ "$repeat": [text, times], "then": text }</c>.</summary>
    private static JsonNode? Expand(JsonNode? node) => node switch
    {
        JsonObject { } obj when obj["$repeat"] is JsonArray repeat => string.Concat(Enumerable.Repeat((string)repeat[0]!, (int)repeat[1]!)) + (string?)obj["then"],
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Expand(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Expand)]),
        _ => node?.DeepClone(),
    };

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
