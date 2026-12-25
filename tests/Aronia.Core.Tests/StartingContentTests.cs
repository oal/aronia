using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Starting content in the manifest (<c>types[].startingContent</c>, issue 242).</summary>
public sealed class StartingContentTests
{
    private const string WithStarting = "sha256:with-starting";

    private static ContentSchema Manifest() => TestSchemas.With(WithStarting,
        ("\"route\": { \"tokens\": [\"parent\", \"slug\"], \"tree\": true },",
         "\"route\": { \"tokens\": [\"parent\", \"slug\"], \"tree\": true },\n\"startingContent\": { \"summary\": \"Start\", \"body\": { \"type\": \"doc\", \"attrs\": { \"schemaVersion\": 1 }, \"content\": [] } },"));

    [Fact]
    public void Reads_starting_content_from_the_manifest_and_keeps_it_out_of_defaults()
    {
        var schema = Manifest();
        var type = schema.FindType("article")!;
        Assert.NotNull(type.Manifest.StartingContent);
        Assert.Equal("Start", (string?)type.Manifest.StartingContent!["summary"]);
        // Defaults are what an empty value is everywhere (old versions, replacePart, new locales): starting content isn't one.
        var defaults = type.CreateDefaults();
        Assert.Null(defaults["summary"]);
        Assert.Empty(defaults["body"]!["content"]!.AsArray());
        // An older manifest without the member reads as none.
        Assert.Null(TestSchemas.Schema.FindType("article")!.Manifest.StartingContent);
    }

    [Fact]
    public void Starting_content_changes_the_manifest_hash_and_produces_no_schema_plan_step()
    {
        var plan = SchemaPlanner.Plan(TestSchemas.Schema, Manifest());
        Assert.Equal(TestSchemas.Schema.Hash, plan.FromHash);
        Assert.Equal(WithStarting, plan.ToHash);
        Assert.Empty(plan.Steps);
        Assert.True(plan.CanApply);
        Assert.True(plan.ConsumerSafe);
    }

    [Fact]
    public void Serializes_and_reads_back_through_the_manifest_document()
    {
        var schema = Manifest();
        var json = System.Text.Json.JsonSerializer.Serialize(schema.Manifest, AroniaJson.Context.ManifestDocument);
        var document = System.Text.Json.JsonSerializer.Deserialize(json, AroniaJson.Context.ManifestDocument)!;
        var type = document.Types.Single(t => t.Key == "article");
        Assert.Equal("Start", (string?)type.StartingContent!["summary"]);
        Assert.Equal("doc", (string?)type.StartingContent!["body"]!["type"]);
    }
}
