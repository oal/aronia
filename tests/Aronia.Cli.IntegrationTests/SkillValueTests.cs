using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aronia.Cli.Skill;
using Aronia.Media.NetVips;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The skill's reference of plan values (docs/spec/08-agents.md#skills-and-agent-documentation): every field kind has a
/// row, every value the table shows applies to the test model without a refusal, and the values it says aren't accepted
/// are refused.
/// </summary>
public sealed class SkillValueTests
{
    private static readonly Guid Seed = new("9a4f0e6b-6b2d-4c58-8a29-5f0d7c1e3b44");

    [Fact]
    public void Every_field_kind_has_a_row_in_the_field_type_table()
    {
        var kinds = Aronia.Cli.Skill.SkillGenerator.FieldTypeTable.Rows.SelectMany(r => r.Kinds).ToList();
        Assert.Equal(kinds.Count, kinds.Distinct(StringComparer.Ordinal).Count());
        foreach (var kind in Enum.GetValues<FieldKind>())
        {
            var name = char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];
            Assert.Contains(name, kinds);
        }
        foreach (var row in Aronia.Cli.Skill.SkillGenerator.FieldTypeTable.Rows)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.CSharp));
            Assert.NotEmpty(row.Kinds);
        }
    }

    [Fact]
    public void Every_field_kind_has_a_row_in_the_values_table()
    {
        var kinds = FieldValueTable.Rows.SelectMany(r => r.Kinds).ToList();
        Assert.Equal(kinds.Count, kinds.Distinct(StringComparer.Ordinal).Count());
        foreach (var row in FieldValueTable.Rows)
        {
            Assert.NotEmpty(row.Examples);
            Assert.All(row.Examples, e => Assert.Contains(e.Kind, row.Kinds));
            Assert.All(row.Refusals, r => Assert.Contains(r.Kind, row.Kinds));
        }
        foreach (var kind in Enum.GetValues<FieldKind>())
        {
            var name = char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];
            Assert.Contains(name, kinds);
        }
    }

    [Fact]
    public async Task Every_value_in_the_table_applies_to_the_test_model_without_a_refusal()
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-skill-values-blobs-").FullName;
        try
        {
            await using var host = await StartAsync(blobs);
            using var cli = new CliSession(host);
            await cli.LoginAsync();
            var folder = MakePlanFolder(cli, out var sha256);

            Guid kariId = Guid.CreateVersion7(), tag2Id = Guid.CreateVersion7(), tag3Id = Guid.CreateVersion7();
            var steps = new JsonArray();
            var fields = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

            JsonObject Create(string type, string key, string? site = null, string? locale = null, string? parentKey = null, Guid? id = null)
            {
                var fieldValues = new JsonObject();
                fields[key] = fieldValues;
                var step = new JsonObject { ["create"] = type, ["key"] = key, ["fields"] = fieldValues };
                if (id is { } value)
                {
                    step["id"] = value.ToString();
                }
                if (site is not null)
                {
                    step["site"] = site;
                }
                if (locale is not null)
                {
                    step["locale"] = locale;
                }
                if (parentKey is not null)
                {
                    step["parent"] = new JsonObject { ["$key"] = parentKey };
                }
                steps.Add(step);
                return fieldValues;
            }

            Create("author", "kari", id: kariId)["name"] = "Kari";
            Create("tag", "news", locale: "en")["label"] = "News";
            Create("tag", "tag2", locale: "en", id: tag2Id)["label"] = "Two";
            Create("tag", "tag3", locale: "en", id: tag3Id)["label"] = "Three";
            Create("hero", "shared-hero")["headline"] = "Shared hero";
            Create("landingPage", "about", site: "main");
            Create("article", "article", site: "main", locale: "en", parentKey: "about").Also(f =>
            {
                f["slug"] = "article";
                f["heading"] = "Article";
                f["publishedOn"] = "2027-03-01";
            });
            Create("article", "article2", site: "main", locale: "en", parentKey: "about").Also(f =>
            {
                f["slug"] = "article-2";
                f["heading"] = "Article 2";
                f["publishedOn"] = "2027-03-01";
            });
            Create("article", "article3", site: "main", locale: "en", parentKey: "about").Also(f =>
            {
                f["slug"] = "article-3";
                f["heading"] = "Article 3";
                f["publishedOn"] = "2027-03-01";
            });
            Create("image", "hero-image", locale: "en")["alt"] = "Hero";
            Create("image", "hero-image-sha", locale: "en")["alt"] = "Hero 2";

            var targets = new Dictionary<(string Kind, string Name), (string Entry, string Field)>
            {
                [("text", "text")] = ("about", "heading"),
                [("slug", "slug")] = ("about", "slug"),
                [("enum", "enum")] = ("about", "status"),
                [("number", "number")] = ("about", "readingMinutes"),
                [("boolean", "boolean")] = ("about", "featured"),
                [("decimal", "decimal")] = ("about", "price"),
                [("date", "date")] = ("about", "publishedOn"),
                [("time", "time")] = ("about", "opensAt"),
                [("instant", "instant")] = ("about", "eventStart"),
                [("geo", "geo")] = ("about", "location"),
                [("list", "list")] = ("about", "keywords"),
                [("richText", "inline")] = ("about", "body"),
                [("richText", "file")] = ("about", "teaser"),
                [("richText", "html")] = ("about", "body"),
                [("richText", "htmlFile")] = ("about", "body"),
                [("richText", "document")] = ("article", "body"),
                [("link", "internal")] = ("article", "callToAction"),
                [("link", "external")] = ("article2", "callToAction"),
                [("ref", "key")] = ("article", "author"),
                [("ref", "id")] = ("article2", "author"),
                [("ref", "string")] = ("article3", "author"),
                [("refs", "refs")] = ("article", "tags"),
                [("asset", "ref")] = ("article", "hero"),
                [("asset", "asset")] = ("article2", "hero"),
                [("blob", "file")] = ("hero-image", "blob"),
                [("blob", "sha256")] = ("hero-image-sha", "blob"),
                [("object", "object")] = ("article", "social"),
                [("objects", "objects")] = ("about", "links"),
                [("component", "embedded")] = ("article", "feature"),
                [("component", "shared")] = ("article2", "feature"),
                [("components", "components")] = ("article", "sections"),
                [("json", "json")] = ("about", "extra"),
            };
            var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{{id}}"] = kariId.ToString(),
                ["{{tag2}}"] = tag2Id.ToString(),
                ["{{tag3}}"] = tag3Id.ToString(),
                ["{{sha256}}"] = sha256,
            };
            var placed = new HashSet<(string Kind, string Name)>();
            foreach (var row in FieldValueTable.Rows)
            {
                foreach (var example in row.Examples)
                {
                    Assert.True(targets.TryGetValue((example.Kind, example.Name), out var target),
                        $"The table's value for {example.Kind} ({example.Name}) has no test target.");
                    var json = Replace(example.Json, replacements);
                    Assert.DoesNotContain("{{", json, StringComparison.Ordinal);
                    fields[target.Entry][target.Field] = JsonNode.Parse(json);
                    Assert.True(placed.Add((example.Kind, example.Name)));
                }
            }
            Assert.Equal(targets.Count, placed.Count);

            var plan = Path.Combine(folder, "values.json");
            File.WriteAllText(plan, new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = Seed.ToString(),
                ["changeset"] = new JsonObject { ["title"] = "Values" },
                ["steps"] = steps,
            }.ToJsonString());
            var applied = (await cli.RunAsync("apply", plan)).Ok();
            Assert.NotEmpty(applied.Data!["steps"]!.AsArray());
        }
        finally
        {
            Directory.Delete(blobs, recursive: true);
        }
    }

    [Fact]
    public async Task The_values_the_table_says_are_not_accepted_are_refused()
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-skill-values-blobs-").FullName;
        try
        {
            await using var host = await StartAsync(blobs);
            using var cli = new CliSession(host);
            await cli.LoginAsync();
            var folder = MakePlanFolder(cli, out var sha256);
            var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{{id}}"] = Guid.NewGuid().ToString(),
                ["{{sha256}}"] = sha256,
            };
            var refusals = FieldValueTable.Rows.SelectMany(r => r.Refusals.Select(f => (Row: r, Refusal: f))).ToList();
            Assert.NotEmpty(refusals);
            foreach (var (row, refusal) in refusals)
            {
                JsonObject entry = refusal.Kind switch
                {
                    "ref" => new JsonObject
                    {
                        ["create"] = "article", ["key"] = "bad", ["site"] = "main", ["locale"] = "en",
                        ["fields"] = new JsonObject
                        {
                            ["slug"] = "bad", ["heading"] = "Bad", ["publishedOn"] = "2027-03-01",
                            ["author"] = JsonNode.Parse(Replace(refusal.Json, replacements)),
                        },
                    },
                    "blob" => new JsonObject
                    {
                        ["create"] = "image", ["key"] = "bad", ["locale"] = "en",
                        ["fields"] = new JsonObject { ["blob"] = JsonNode.Parse(Replace(refusal.Json, replacements)) },
                    },
                    "list" => new JsonObject
                    {
                        ["create"] = "landingPage", ["key"] = "bad", ["site"] = "main",
                        ["fields"] = new JsonObject
                        {
                            ["slug"] = "bad", ["heading"] = "Bad", ["publishedOn"] = "2027-03-01",
                            ["keywords"] = JsonNode.Parse(Replace(refusal.Json, replacements)),
                        },
                    },
                    _ => throw new InvalidOperationException($"No refusal plan for {refusal.Kind} ({refusal.Name})."),
                };
                var plan = Path.Combine(folder, $"refused-{refusal.Kind}.json");
                File.WriteAllText(plan, new JsonObject
                {
                    ["version"] = 1,
                    ["namespace"] = Guid.NewGuid().ToString(),
                    ["changeset"] = new JsonObject { ["title"] = $"Refuse {refusal.Kind}" },
                    ["steps"] = new JsonArray(entry),
                }.ToJsonString());
                var refused = await cli.RunAsync("apply", plan);
                Assert.True(refused.Exit != 0, $"{row.Label}: {refusal.Kind} ({refusal.Name}) was accepted.");
                Assert.True((string?)refused.Problem["code"] == refusal.Code && (string?)refused.Problem["reason"] == refusal.Reason,
                    $"{refusal.Kind} ({refusal.Name}) expected {refusal.Code}/{refusal.Reason}, answered {refused.Problem.ToJsonString()}");
            }
        }
        finally
        {
            Directory.Delete(blobs, recursive: true);
        }
    }

    [Fact]
    public async Task Skill_prints_the_model_guide_only_for_a_project_with_a_model_and_links_the_documentation()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var withFrontEnd = (await cli.RunAsync("skill", "print")).Ok().Data!;
        Assert.Contains("## The front end", (string)withFrontEnd["skill"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("## Changing the model", (string)withFrontEnd["skill"]!, StringComparison.Ordinal);
        Assert.Contains("| Kind | Value in a plan |", (string)withFrontEnd["reference"]!, StringComparison.Ordinal);
        Assert.Contains("aronia docs read topics/plans", (string)withFrontEnd["reference"]!, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"),
            """{ "environments": { "local": { "url": "http://localhost" } }, "model": "Example.Model" }""");
        var withModel = (await cli.RunAsync("skill", "print")).Ok().Data!;
        Assert.Contains("## Changing the model", (string)withModel["skill"]!, StringComparison.Ordinal);
        Assert.Contains("ARN0021", (string)withModel["skill"]!, StringComparison.Ordinal);
        Assert.Contains("aronia docs read topics/content-model", (string)withModel["skill"]!, StringComparison.Ordinal);
        Assert.Contains("aronia docs read ref/js", (string)withModel["skill"]!, StringComparison.Ordinal);
        Assert.Contains("aronia docs read topics/razor", (string)withModel["skill"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("razor-sites", (string)withModel["skill"]!, StringComparison.Ordinal);
    }

    private static Task<AroniaTestHost> StartAsync(string blobs) =>
        AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<MainSite>().UseFileSystemBlobs(blobs).UseNetVips(),
            configuration: new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "http://localhost:3000" });

    /// <summary>A plan folder with the files the table's CLI forms name, and the JPEG's SHA-256.</summary>
    private static string MakePlanFolder(CliSession cli, out string sha256)
    {
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        File.WriteAllText(Path.Combine(folder, "texts", "a.md"), "Hello from a file.");
        File.WriteAllText(Path.Combine(folder, "texts", "page.html"), "<p>Hello from HTML.</p>");
        var jpeg = Path.Combine(folder, "files", "hero.jpg");
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), jpeg);
        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(jpeg)));
        return folder;
    }

    private static string Replace(string text, IReadOnlyDictionary<string, string> replacements)
    {
        foreach (var (token, value) in replacements)
        {
            text = text.Replace(token, value, StringComparison.Ordinal);
        }
        return text;
    }
}

internal static class JsonObjectExtensions
{
    /// <summary>Configures a JSON object in an expression and returns it.</summary>
    public static JsonObject Also(this JsonObject value, Action<JsonObject> configure)
    {
        configure(value);
        return value;
    }
}
