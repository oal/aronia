using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>The build writes the manifest the generator emits, and the committed files are current.</summary>
public sealed class ManifestTests
{
    [Theory]
    [InlineData("samples/Example.Model/aronia.schema.json")]
    [InlineData("tests/Aronia.TestModel/aronia.schema.json")]
    [InlineData("tests/Aronia.PackageModel/aronia.schema.json")]
    [InlineData("tests/Aronia.TestPackageModel/aronia.schema.json")]
    [InlineData("tests/Aronia.FormsPackageModel/aronia.schema.json")]
    public void The_committed_manifest_matches_the_generated_one(string path)
    {
        var expected = path.StartsWith("samples", StringComparison.Ordinal)
            ? Example.Model.ExampleModel.ManifestJson
            : path.Contains("FormsPackageModel", StringComparison.Ordinal) ? Aronia.FormsPackageModel.FormsOnlyModel.ManifestJson
            : path.Contains("TestPackageModel", StringComparison.Ordinal) ? Aronia.TestPackageModel.PackageOnlyModel.ManifestJson
            : path.Contains("PackageModel", StringComparison.Ordinal) ? Aronia.PackageModel.PackageSiteModel.ManifestJson : TestModel.TestModel.ManifestJson;
        var committed = File.ReadAllText(Path.Combine(RepositoryRoot(), path)).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(expected + "\n", committed);
    }

    [Fact]
    public void The_manifest_describes_every_field()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!;
        Assert.Equal(1, (int)manifest["formatVersion"]!);
        Assert.Equal(TestModel.TestModel.ManifestHash, (string?)manifest["hash"]);

        var page = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "landingPage")!;
        Assert.Equal("page", (string?)page["kind"]);
        Assert.Equal("LandingPage", (string?)page["name"]);
        Assert.Equal("heading", (string?)page["titleField"]);
        Assert.Equal(["parent", "slug"], page["route"]!["tokens"]!.AsArray().Select(t => (string?)t));

        JsonNode Field(string key) => page["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;
        Assert.Equal(("slug", true, true), ((string?)Field("slug")["kind"], (bool)Field("slug")["required"]!, (bool)Field("slug")["builtIn"]!));
        Assert.Equal(("text", true, false, 80), ((string?)Field("heading")["kind"], (bool)Field("heading")["required"]!, (bool)Field("heading")["nullable"]!, (int)Field("heading")["constraints"]!["maxLength"]!));
        Assert.True((bool)Field("summary")["nullable"]!);
        Assert.Equal("Welcome", (string?)Field("tagline")["default"]);
        Assert.Equal(("number", "int32", 0), ((string?)Field("readingMinutes")["kind"], (string?)Field("readingMinutes")["format"], (int)Field("readingMinutes")["default"]!));
        Assert.Equal(600, (double)Field("readingMinutes")["constraints"]!["max"]!);
        Assert.Equal("int64", (string?)Field("views")["format"]);
        Assert.Equal(("float64", true), ((string?)Field("rating")["format"], (bool)Field("rating")["nullable"]!));
        Assert.Equal(("boolean", false), ((string?)Field("featured")["kind"], (bool)Field("featured")["default"]!));
        Assert.Equal("date", (string?)Field("publishedOn")["kind"]);
        Assert.Equal("time", (string?)Field("opensAt")["kind"]);
        Assert.Equal("instant", (string?)Field("eventStart")["kind"]);
        Assert.Equal("richText", (string?)Field("body")["kind"]);
        Assert.Equal("doc", (string?)Field("body")["default"]!["type"]);
        Assert.All(page["fields"]!.AsArray(), f => Assert.False((bool)f!["localized"]!));

        var sites = manifest["sites"]!.AsArray();
        Assert.Equal(["canonical", "docs", "hosts", "main", "redirecting"], sites.Select(s => (string?)s!["id"]));
        Assert.Equal("localePrefix", (string?)sites[1]!["urlStrategy"]);
        // The fallback options appear only on sites that set them.
        Assert.Equal("canonical", (string?)sites[0]!["fallbackRouting"]);
        Assert.True((bool)sites[0]!["fieldFallback"]!);
        Assert.Equal("redirect", (string?)sites[4]!["fallbackRouting"]);
        Assert.Equal("hostPerLocale", (string?)sites[2]!["urlStrategy"]);
        Assert.Null(sites[1]!["fallbackRouting"]);
    }

    [Fact]
    public void The_sample_and_test_model_starting_content_is_the_json_the_typed_member_names()
    {
        static string Content(string manifest, string type) => JsonNode.Parse(manifest)!
            .AsObject()["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["startingContent"]!.ToJsonString();

        // The typed StartingContent property writes the same manifest value as this JSON form.
        Assert.Equal(
            JsonNode.Parse("""{ "body": { "$markdown": "## Overview\nStart with what the reader will learn.\n\n## Details\nThen the details that back it up." } }""")!.ToJsonString(),
            Content(Example.Model.ExampleModel.ManifestJson, "article"));

        var expected = JsonNode.Parse("""
            {
              "summary": "Starting summary",
              "body": { "$markdown": "## Before you start\nFill in the details.\n\n:::starterBanner{#shared headline=\"Inline markdown banner\"}\n:::" },
              "tagline": "Starting tagline",
              "blocks": [
                { "type": "starterBanner", "fields": { "headline": "Starting banner", "answer": { "$markdown": "## Starting answer\nIt works." } } }
              ],
              "restricted": "Starting restricted"
            }
            """)!;
        Assert.Equal(expected.ToJsonString(), Content(TestModel.TestModel.ManifestJson, "starter"));
    }

    [Fact]
    public async Task The_query_api_serves_the_manifest()
    {
        await using var host = await Hosts.StartAsync();
        var reply = (await host.Query.GetJson("schema")).Expect(HttpStatusCode.OK);
        Assert.Equal(TestModel.TestModel.ManifestHash, (string?)reply.Json["hash"]);
        Assert.Equal(TestModel.TestModel.ManifestHash, reply.Header("Aronia-Schema"));
    }

    internal static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}
