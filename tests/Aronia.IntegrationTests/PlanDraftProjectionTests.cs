using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// The draft documents and routes of a plan that only creates entries and sets fields are made after its last step, each once. They are
/// what projecting after every step makes, whatever order the steps come in, and a plan that publishes makes none.
/// </summary>
public sealed class PlanDraftProjectionTests
{
    private static readonly Guid Namespace = new("7e1f4c52-90ab-4d3c-8b16-5a2d7c9e0f43");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string key) => DeterministicId.Create(Namespace, key).ToString();

    private static JsonObject Key(string key) => new() { ["$key"] = key };

    private static JsonObject Page(string key, JsonNode? parent) => new()
    {
        ["create"] = "landingPage", ["key"] = key, ["site"] = "main", ["parent"] = parent,
        ["fields"] = new JsonObject { ["slug"] = key, ["heading"] = "Heading " + key, ["publishedOn"] = "2027-03-01" },
    };

    private static JsonObject Set(string entry, JsonObject fields) => new() { ["set"] = new JsonObject { ["id"] = entry }, ["fields"] = fields };

    private static JsonObject Plan(bool publish, params JsonNode[] steps) => new()
    {
        ["version"] = 1, ["namespace"] = Namespace.ToString(), ["changeset"] = new JsonObject { ["title"] = "Plan" },
        ["steps"] = new JsonArray(steps), ["publish"] = publish,
    };

    private static async Task<string> ApplyAsync(AroniaTestHost host, JsonObject plan)
    {
        var reply = (await host.Authoring.PostConfirmed("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return (string)reply.Json["changeset"]!;
    }

    private static Task<string?> PathAsync(AroniaTestHost host, string entry, string changeset) =>
        Database.ScalarTextAsync(host, "SELECT string_agg(path, ', ' ORDER BY path) FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'", entry, changeset);

    /// <summary>A step that has the plan's drafts projected after each step.</summary>
    private static async Task<JsonNode[]> WithAsync(AroniaTestHost host, bool eager, params JsonNode[] steps)
    {
        if (!eager)
        {
            return steps;
        }
        var author = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Leaves" } });
        return [.. steps, new JsonObject { ["delete"] = new JsonObject { ["id"] = author } }];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_created_before_their_parents_are_drafted_below_them(bool eager)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");

        var changeset = await ApplyAsync(host, Plan(false, await WithAsync(host, eager,
            Page("leaf", Key("branch")), Page("branch", Key("trunk")), Page("trunk", new JsonObject { ["id"] = root }))));

        Assert.Equal("/trunk", await PathAsync(host, Id("trunk"), changeset));
        Assert.Equal("/trunk/branch", await PathAsync(host, Id("branch"), changeset));
        Assert.Equal("/trunk/branch/leaf", await PathAsync(host, Id("leaf"), changeset));
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(DISTINCT entry_id) FROM aronia.draft_documents WHERE layer_id = $1::uuid AND type = 'landingPage'", changeset));
    }

    /// <summary>Several levels of a published tree get other slugs, deepest first, with a drafted and an undrafted page below them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renaming_several_levels_moves_what_is_below_each(bool eager)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", a);
        var c = await Routes.PageAsync(host, "c", b);
        var d = await Routes.PageAsync(host, "d", c);

        var changeset = await ApplyAsync(host, Plan(false, await WithAsync(host, eager,
            Set(c, new JsonObject { ["heading"] = "Drafted" }), Set(b, new JsonObject { ["slug"] = "b2" }), Set(a, new JsonObject { ["slug"] = "a2" }))));

        Assert.Equal("/a2", await PathAsync(host, a, changeset));
        Assert.Equal("/a2/b2", await PathAsync(host, b, changeset));
        Assert.Equal("/a2/b2/c", await PathAsync(host, c, changeset));
        Assert.Equal("/a2/b2/c/d", await PathAsync(host, d, changeset));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paths_taken_from_another_entry_or_a_mount_follow_what_later_steps_set(bool eager)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var settings = await Routes.SettingsAsync(host, await Routes.PageAsync(host, "news", root));
        var story = Routes.Story("tale");

        var changeset = await ApplyAsync(host, Plan(false, await WithAsync(host, eager,
            new JsonObject { ["create"] = "story", ["key"] = "tale", ["site"] = "main", ["fields"] = story["fields"]!.DeepClone() },
            new JsonObject { ["create"] = "product", ["key"] = "roadster", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = Key("bikes") } },
            Set(settings, new JsonObject { ["newsPage"] = Key("journal") }),
            Page("journal", new JsonObject { ["id"] = root }),
            new JsonObject { ["create"] = "category", ["key"] = "bikes", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } })));

        Assert.Equal("/journal/2027/tale", await PathAsync(host, Id("tale"), changeset));
        Assert.Equal("/products/bikes/roadster", await PathAsync(host, Id("roadster"), changeset));
    }

    [Fact]
    public async Task A_plan_that_publishes_leaves_no_drafts_behind_and_one_that_does_not_has_them()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        JsonObject Many(string prefix, bool publish) =>
            Plan(publish, [.. Enumerable.Range(0, 12).Select(i => (JsonNode)Page($"{prefix}-{i}", new JsonObject { ["id"] = root }))]);

        await ApplyAsync(host, Many("published", true));

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT (SELECT count(*) FROM aronia.draft_documents) + (SELECT count(*) FROM aronia.draft_routes)"));
        Assert.Equal(12, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND path LIKE '/published-%'"));

        await ApplyAsync(host, Many("drafted", false));
        Assert.Equal(12, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE kind = 'canonical' AND path LIKE '/drafted-%'"));
    }

    [Fact]
    public async Task A_dry_run_leaves_nothing_and_applying_again_changes_nothing()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        JsonObject Two() => new() { ["plan"] = Plan(false, Page("child", Key("parent")), Page("parent", new JsonObject { ["id"] = root })) };
        const string rows = "SELECT (SELECT count(*) FROM aronia.draft_documents) + (SELECT count(*) FROM aronia.draft_routes)";

        (await host.Authoring.PostJson("plans/apply?dryRun=true", Two())).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, rows));

        var changeset = (string)(await host.Authoring.PostJson("plans/apply", Two())).Expect(HttpStatusCode.OK).Json["changeset"]!;
        var before = await Database.ScalarAsync(host, rows);
        Assert.Equal("/parent/child", await PathAsync(host, Id("child"), changeset));
        var again = Two();
        again["plan"]!["changeset"]!["id"] = changeset;
        (await host.Authoring.PostJson("plans/apply", again)).Expect(HttpStatusCode.OK);
        Assert.Equal(before, await Database.ScalarAsync(host, rows));
    }

    /// <summary>A plan applied in chunks has each chunk's drafts when it commits, and a parent's in a later one moves its children there.</summary>
    [Fact]
    public async Task A_plan_applied_in_chunks_drafts_what_each_wrote()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "2", ["Aronia:Plans:ChunkSize"] = "2" });
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var plan = Plan(false, Page("one", new JsonObject { ["id"] = section }), Page("two", Key("one")), Page("three", Key("two")), Set(section, new JsonObject { ["slug"] = "renamed" }));

        var run = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.Accepted).Json["run"]!;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.True((string?)done["state"] == "succeeded", done.ToJsonString());
        var changeset = (string)done["result"]!["changeset"]!;
        Assert.Equal("/renamed/one", await PathAsync(host, Id("one"), changeset));
        Assert.Equal("/renamed/one/two", await PathAsync(host, Id("two"), changeset));
        Assert.Equal("/renamed/one/two/three", await PathAsync(host, Id("three"), changeset));
    }

    [Fact]
    public void Only_steps_that_create_and_set_let_the_projections_wait()
    {
        PlanStep create = new() { Create = "author", Key = "a" }, set = new() { Set = "a" };

        Assert.True(PlanExecutor.CanDeferProjections([create, set]));
        foreach (var other in new PlanStep[] { new() { Move = "a" }, new() { Delete = "a" }, new() { Unpublish = "a" },
            create with { After = "b" }, create with { Before = "b" }, set with { Visibility = ["members"] } })
        {
            Assert.False(PlanExecutor.CanDeferProjections([create, other]), other.ToString());
        }
    }
}
