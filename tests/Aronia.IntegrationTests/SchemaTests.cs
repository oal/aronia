using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Schema;

namespace Aronia.IntegrationTests;

/// <summary>Schema plans: the diff between the applied manifest and the code's manifest.</summary>
public sealed class SchemaTests
{
    [Fact]
    public async Task Startup_applies_the_code_manifest()
    {
        await using var host = await Hosts.StartAsync();
        var hash = TestModel.TestModel.ManifestHash;

        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions WHERE number = 1 AND hash = $1", hash));
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sites"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "schema.applied"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK);
        Assert.True((bool)plan.Json["upToDate"]!);
        Assert.Empty(plan.Json["plan"]!["steps"]!.AsArray());

        var schema = (await host.Authoring.GetJson("schema")).Expect(HttpStatusCode.OK);
        Assert.True((bool)schema.Json["applied"]!);
        Assert.Equal(hash, (string?)schema.Json["manifest"]!["hash"]);
    }

    [Fact]
    public async Task Applying_a_plan_adds_a_field()
    {
        await using var host = await Hosts.StartAsync();
        await PretendAppliedAsync(host, WithoutField("bio"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK);
        // bio is the author's only localized field, so adding it gives the type variants too.
        var steps = plan.Json["plan"]!["steps"]!.AsArray();
        Assert.Equal(["addField", "localize"], steps.Select(s => (string?)s!["kind"]));
        Assert.Equal("createVariants", (string?)steps[1]!["actions"]![0]!["kind"]);
        var step = steps[0]!;
        Assert.Equal("addField", (string?)step["kind"]);
        Assert.Equal("author", (string?)step["type"]);
        Assert.Equal("bio", (string?)step["field"]);
        Assert.True((bool)step["consumerSafe"]!);
        Assert.True((bool)plan.Json["plan"]!["canApply"]!);

        var dry = (await host.Authoring.PostJson("schema/apply?dryRun=true", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.True((bool)dry.Json["dryRun"]!);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));

        var applied = (await host.Authoring.PostJson("schema/apply", new JsonObject { ["expectedHash"] = TestModel.TestModel.ManifestHash })).Expect(HttpStatusCode.OK);
        Assert.True((bool)applied.Json["applied"]!);
        Assert.Equal(2, (int)applied.Json["revision"]!);
        Assert.Equal(2, await Database.CountEventsAsync(host, "schema.applied"));
        Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["upToDate"]!);
    }

    [Fact]
    public async Task A_plan_bound_to_another_hash_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["expectedHash"] = "sha256:something-else" }))
            .Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
    }

    [Fact]
    public async Task A_plan_with_a_kind_change_is_refused_and_stops_startup()
    {
        await using var host = await Hosts.StartAsync();
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!;
        var author = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!;
        author["fields"]!.AsArray().Single(f => (string?)f!["key"] == "bio")!["kind"] = "richText";
        author["fields"]!.AsArray().Single(f => (string?)f!["key"] == "bio")!["default"] = JsonNode.Parse("""{"type":"doc","attrs":{"schemaVersion":1},"content":[]}""");
        manifest["hash"] = "sha256:older";
        await PretendAppliedAsync(host, manifest.ToJsonString());

        var problem = (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Contains("author.bio", (string?)problem["detail"], StringComparison.Ordinal);

        var initializer = host.Services.GetRequiredService<AroniaInitializer>();
        var ex = await Assert.ThrowsAsync<AroniaStartupException>(() => initializer.InitializeAsync(CancellationToken.None));
        Assert.Contains("author.bio", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Documents_published_under_an_older_manifest_are_read_in_the_current_shape()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET schema_hash = 'sha256:older', doc = doc #- '{fields,tagline}' WHERE entry_id = $1", Guid.Parse(id));

        var entry = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json["entry"]!;

        Assert.Equal("Welcome", (string?)entry["fields"]!["tagline"]);
    }

    private static string WithoutField(string field)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!;
        var author = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!;
        var fields = author["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == field));
        manifest["hash"] = "sha256:older";
        return manifest.ToJsonString();
    }

    /// <summary>Rewrites the applied revision as if the database had applied an older manifest.</summary>
    private static async Task PretendAppliedAsync(Testing.AroniaTestHost host, string manifest)
    {
        ContentSchema.Parse(manifest);
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest);
    }
}
