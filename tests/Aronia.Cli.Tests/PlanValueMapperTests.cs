using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Content;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>Plan value mapping keeps the transient state of one call out of the next.</summary>
public sealed class PlanValueMapperTests
{
    private static readonly SchemaManifest Schema = new()
    {
        FormatVersion = 1,
        Hash = "sha256:0",
        Types =
        [
            new ManifestType
            {
                Key = "article",
                Name = "Article",
                Kind = "entry",
                Fields =
                [
                    new ManifestField { Key = "title", Kind = "text" },
                    new ManifestField { Key = "body", Kind = "richText" },
                    new ManifestField { Key = "meta", Kind = "json" },
                    new ManifestField { Key = "seo", Kind = "object", Object = "Seo" },
                ],
            },
        ],
        Objects =
        [
            new ManifestObject
            {
                Name = "Seo",
                Fields =
                [
                    new ManifestField { Key = "shown", Kind = "boolean", Default = JsonSerializer.SerializeToElement(true) },
                    new ManifestField { Key = "note", Kind = "text" },
                    new ManifestField { Key = "details", Kind = "object", Object = "Detail" },
                ],
            },
            new ManifestObject
            {
                Name = "Detail",
                Fields =
                [
                    new ManifestField { Key = "shown", Kind = "boolean", Default = JsonSerializer.SerializeToElement(true) },
                    new ManifestField { Key = "label", Kind = "text" },
                ],
            },
        ],
    };

    private static readonly ManifestField ArticleSeo = PlanRules.Current(Schema.Types[0].Fields, "seo")!;
    private static readonly ManifestField ArticleMeta = PlanRules.Current(Schema.Types[0].Fields, "meta")!;

    private static PlanValueMapper Mapper(string folder, Connection? connection = null)
    {
        var references = new PlanImages.References(
            new Dictionary<string, IReadOnlyList<JsonObject>>(), new Dictionary<JsonObject, IReadOnlyList<string>>(),
            new Dictionary<JsonObject, string?>(), new Dictionary<string, IReadOnlyList<string>>());
        return new PlanValueMapper(new PlanValueMapper.Context(
            Schema, folder, "plan.yaml", new PlanLinks(_ => Guid.Empty, _ => null), references,
            new HashSet<JsonNode>(), key => key, new Dictionary<string, string>(), Connection: connection!, new HashSet<string>()));
    }

    private static Connection StubConnection(string folder, out CliOutput output)
    {
        var context = new CliContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            IsTerminal = false,
            WorkingDirectory = folder,
            GetEnvironmentVariable = name => name == "ARONIA_CONFIG_DIR" ? Path.Combine(folder, ".config") : null,
        };
        output = new CliOutput(context, OutputFormat.Json);
        var connection = Connection.Open(context, output, "http://localhost:5999");
        connection.Client.Token = "test";
        return connection;
    }

    [Fact]
    public void A_rich_text_pending_write_is_read_for_is_default_but_not_for_same()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-mapper-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "body.md"), "Old");
            var stored = Markdown.ToRichText("Pending").Document;
            var defaultDoc = JsonDocument.Parse(stored.ToJsonString()).RootElement.Clone();
            var field = new ManifestField { Key = "body", Kind = "richText", Default = defaultDoc };
            var plan = new JsonObject { ["$markdown"] = "@body.md" };
            var mapper = Mapper(folder);

            var written = mapper.MapField(stored, plan.DeepClone(), beforePresent: true, field, "/steps/0", locale: "nb");

            Assert.True(JsonNode.DeepEquals(plan, written));
            var pending = Assert.Single(mapper.TextWrites);
            Assert.Equal(Path.GetFullPath(Path.Combine(folder, "body.md")), Path.GetFullPath(pending.Path));
            Assert.Equal(["body.md"], mapper.Texts);
            Assert.True(mapper.IsDefault(plan, field, fromPlan: true));
            var textField = new ManifestField { Key = "other", Kind = "text" };
            Assert.False(mapper.Same(stored, plan, beforePresent: true, textField));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Successive_map_fields_keep_their_own_origin_and_comparison_state()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-mapper-").FullName;
        try
        {
            var mapper = Mapper(folder);
            var field = PlanRules.Current(Schema.Types[0].Fields, "title")!;
            var host = JsonValue.Create("Host")!;
            var plan = JsonValue.Create("Plan")!;

            var mapped = mapper.MapField(host, plan, beforePresent: true, field, "/steps/0", locale: "nb");

            Assert.Equal("Host", (string?)mapped);
            Assert.True(mapper.Same(JsonValue.Create("Host"), JsonValue.Create("Host"), beforePresent: true, field));
            Assert.False(mapper.Same(JsonValue.Create("Host"), plan, beforePresent: true, field));
            Assert.False(mapper.IsDefault(JsonValue.Create("Question"), field, fromPlan: true));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Json_and_field_object_call_state_is_isolated_between_sequential_calls()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-mapper-").FullName;
        try
        {
            var mapper = Mapper(folder);

            var json = mapper.MapField(JsonNode.Parse("""{"a":1}""")!, JsonNode.Parse("""{"b":2}""")!, beforePresent: true, ArticleMeta, "/steps/0");
            Assert.Equal("""{"a":1}""", json!.ToJsonString());
            var sameJson = mapper.MapField(JsonNode.Parse("""{"a":1}""")!, JsonNode.Parse("""{"a":1}""")!, beforePresent: true, ArticleMeta, "/steps/0");
            Assert.Equal("""{"a":1}""", sameJson!.ToJsonString());

            var warm = mapper.MapField(new JsonObject { ["details"] = new JsonObject { ["shown"] = true }, ["note"] = "Host" },
                new JsonObject { ["details"] = new JsonObject() }, beforePresent: true, ArticleSeo, "/steps/0");
            Assert.Equal("""{"details":{},"note":"Host"}""", warm!.ToJsonString());
            var defaults = mapper.MapField(new JsonObject { ["shown"] = true, ["note"] = "Host" },
                new JsonObject(), beforePresent: true, ArticleSeo, "/steps/0");
            Assert.Equal("""{"note":"Host"}""", defaults!.ToJsonString());
            var changed = mapper.MapField(new JsonObject { ["shown"] = false }, new JsonObject(), beforePresent: true, ArticleSeo, "/steps/0");
            Assert.Equal("""{"shown":false}""", changed!.ToJsonString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Two_values_for_the_same_text_file_warn_inline_and_keep_one_pending_write()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-mapper-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "body.md"), "Old");
            var field = new ManifestField { Key = "body", Kind = "richText" };
            var plan = new JsonObject { ["$markdown"] = "@body.md" };
            using var connection = StubConnection(folder, out var output);
            var mapper = Mapper(folder, connection);

            var first = mapper.MapField(Markdown.ToRichText("First").Document, plan.DeepClone(), beforePresent: true, field, "/steps/0");
            var second = mapper.MapField(Markdown.ToRichText("Second").Document, plan.DeepClone(), beforePresent: true, field, "/steps/1");

            Assert.True(JsonNode.DeepEquals(plan, first));
            Assert.NotEqual("@body.md", (string?)second!["$markdown"]);
            Assert.Contains("Second", (string?)second["$markdown"]);
            Assert.Single(mapper.TextWrites);
            Assert.Equal(["body.md"], mapper.Texts);
            Assert.Contains(output.Warnings, warning => warning.ToString().Contains("different things", StringComparison.Ordinal)
                && warning.ToString().Contains("/steps/1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
