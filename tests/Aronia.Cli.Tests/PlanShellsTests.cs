using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary><c>export --into</c>'s step shells without a host: create, set and synthetic set steps and their writer state.</summary>
public sealed class PlanShellsTests
{
    private static readonly Guid Namespace = Guid.Parse("6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c");

    private static SchemaManifest Schema(bool localized) => new()
    {
        Sites = [new ManifestSite { Id = "main", Locales = ["en", "nb"], DefaultLocale = "en" }],
        Types =
        [
            new ManifestType
            {
                Key = "article",
                Name = "Article",
                Kind = "entry",
                TitleField = "title",
                Fields =
                [
                    new ManifestField { Key = "title", Kind = "text", Localized = localized },
                    new ManifestField { Key = "slug", Kind = "text" },
                ],
            },
        ],
    };

    private static PlanExport.Exported Exported(SchemaManifest schema, params JsonObject[] steps) =>
        new([.. steps], [], null, "main", false, schema.Types[0], true);

    private static PlanShells.Input Input(
        string id,
        PlanExport.Exported entry,
        SchemaManifest schema,
        Dictionary<string, string>? keyOf = null,
        Dictionary<string, JsonObject>? originals = null,
        Dictionary<string, List<JsonObject>>? originalSetsByEntry = null,
        HashSet<string>? planned = null,
        bool parentMatches = false,
        Dictionary<string, JsonNode>? keptNeighbours = null) => new(
            id,
            entry,
            schema,
            Namespace,
            keyOf ?? [],
            originals ?? new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase),
            originalSetsByEntry ?? new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase),
            planned ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            parentMatches,
            keptNeighbours);

    [Fact]
    public void Build_writes_the_create_shell_and_rewrites_the_plans_set_steps()
    {
        var schema = Schema(localized: false);
        var create = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["site"] = "main",
            ["parent"] = "parent-id",
            ["publishedAt"] = "2026-01-01T00:00:00Z",
            ["fields"] = new JsonObject { ["title"] = "New title" },
        };
        var before = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["id"] = "old-id",
            ["parent"] = new JsonObject { ["$key"] = "parent-id", ["locale"] = "nb", ["extra"] = "kept" },
            ["mode"] = "draft",
            ["publishedAt"] = "2025-01-01T00:00:00Z",
            ["visibility"] = new JsonArray("members"),
            ["fields"] = new JsonObject { ["title"] = "Old title" },
            ["future"] = new JsonObject { ["flag"] = true },
        };
        var originalSet = new JsonObject
        {
            ["set"] = new JsonObject { ["$key"] = "a" },
            ["locale"] = "nb",
            ["visibility"] = new JsonArray("public"),
            ["fields"] = new JsonObject { ["title"] = "Plan nb" },
            ["futureSet"] = 1,
        };
        var keptAfter = new JsonObject { ["$key"] = "prev" };
        var entry = Exported(schema, create);
        var input = Input(
            "placement-id",
            entry,
            schema,
            keyOf: new Dictionary<string, string>(StringComparer.Ordinal) { ["placement-id"] = "article-a", ["parent-id"] = "parent-key" },
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["placement-id"] = before },
            originalSetsByEntry: new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase) { ["placement-id"] = [originalSet] },
            planned: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "placement-id" },
            parentMatches: true,
            keptNeighbours: new Dictionary<string, JsonNode>(StringComparer.Ordinal) { ["after"] = keptAfter });

        var unit = PlanShells.Build(input);

        Assert.Equal("placement-id", unit.Id);
        Assert.Same(entry, unit.Entry);
        Assert.Equal("article-a", unit.Key);
        Assert.Same(before, unit.Before);
        Assert.Same(create, unit.HostCreateStep);
        Assert.True(unit.PlannedVisibility);
        Assert.False(unit.HasVariants);
        Assert.False(unit.LocaleChanged);
        Assert.Empty(unit.Synthetics);
        Assert.Equal("article", (string?)unit.CreateStep["create"]);
        Assert.Equal("article-a", (string?)unit.CreateStep["key"]);
        Assert.Equal("old-id", (string?)unit.CreateStep["id"]);
        Assert.Equal("main", (string?)unit.CreateStep["site"]);
        Assert.Equal("2026-01-01T00:00:00Z", (string?)unit.CreateStep["publishedAt"]);
        Assert.Equal("draft", (string?)unit.CreateStep["mode"]);
        Assert.True(JsonNode.DeepEquals(new JsonArray("members"), unit.CreateStep["visibility"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"$key":"parent-key","extra":"kept"}"""), unit.CreateStep["parent"]));
        Assert.True(JsonNode.DeepEquals(keptAfter, unit.CreateStep["after"]));
        Assert.False(unit.CreateStep.ContainsKey("before"));
        Assert.Equal("Old title", (string?)unit.CreateStep["fields"]!["title"]);
        Assert.Same(unit.CreateStep["fields"], unit.CreateFields);
        Assert.True(unit.CreateStep.ContainsKey("future"));
        Assert.Equal(["create", "key", "id", "site", "parent", "after", "mode", "publishedAt", "fields", "future", "visibility"],
            unit.CreateStep.Select(p => p.Key));
        Assert.False(unit.CreateStep.ContainsKey("set"));
        Assert.Same(unit.CreateFields, unit.CreateWriter.Target);
        Assert.Equal("create", unit.CreateWriter.Name);
        Assert.Null(unit.CreateWriter.StepLocale);
        var host = Assert.Single(unit.HostValues);
        Assert.Equal("title", host.Field.Key);
        Assert.Null(host.Locale);
        Assert.Equal("New title", (string?)host.Value);

        var shell = Assert.Single(unit.OriginalSets);
        Assert.Same(originalSet, shell.Original);
        Assert.Equal("nb", (string?)shell.Step["locale"]);
        Assert.True(JsonNode.DeepEquals(new JsonArray("public"), shell.Step["visibility"]));
        Assert.Equal("Plan nb", (string?)shell.Step["fields"]!["title"]);
        Assert.Equal(1, (int?)shell.Step["futureSet"]);
        Assert.Equal(["set", "locale", "visibility", "fields", "futureSet"], shell.Step.Select(p => p.Key));
        Assert.False(shell.Step.ContainsKey("future"));
        Assert.True(shell.HadFields);
        Assert.Same(shell.Step["fields"], shell.Fields);
        Assert.Same(shell.Fields, shell.Writer.Target);
        Assert.Equal("set:nb", shell.Writer.Name);
        Assert.Equal("nb", shell.Writer.StepLocale);
    }

    [Fact]
    public void Build_adds_synthetic_set_steps_for_host_locales_the_plan_does_not_name()
    {
        var schema = Schema(localized: true);
        var create = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["title"] = "Host en" },
        };
        var hostSet = new JsonObject
        {
            ["set"] = new JsonObject { ["$key"] = "a" },
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["title"] = "Host nb" },
        };
        var before = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "en",
            ["fields"] = new JsonObject(),
        };
        var entry = Exported(schema, create, hostSet);
        var input = Input(
            "a-id",
            entry,
            schema,
            keyOf: new Dictionary<string, string>(StringComparer.Ordinal) { ["a-id"] = "article-a" },
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["a-id"] = before });

        var unit = PlanShells.Build(input);

        Assert.True(unit.HasVariants);
        Assert.False(unit.LocaleChanged);
        Assert.Equal("en", unit.CreateLocale);
        Assert.Equal("en", unit.HostCreateLocale);
        var synthetic = Assert.Single(unit.Synthetics);
        Assert.Equal("nb", (string?)synthetic.Step["locale"]);
        Assert.Equal("article-a", (string?)synthetic.Step["set"]!["$key"]);
        Assert.Empty(synthetic.Fields);
        Assert.Same(synthetic.Step["fields"], synthetic.Fields);
        Assert.Same(synthetic.Fields, synthetic.Writer.Target);
        Assert.Equal("set:nb", synthetic.Writer.Name);
        Assert.Equal("nb", synthetic.Writer.StepLocale);
        Assert.Equal(["en:title", "nb:title"], unit.HostValues.Select(h => $"{h.Locale}:{h.Field.Key}"));
    }

    [Fact]
    public void Build_names_a_synthetic_set_step_by_id_when_the_entry_has_no_key()
    {
        var schema = Schema(localized: true);
        var create = new JsonObject
        {
            ["create"] = "article",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["title"] = "Host en" },
        };
        var hostSet = new JsonObject
        {
            ["set"] = "plain-id",
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["title"] = "Host nb" },
        };
        var before = new JsonObject { ["create"] = "article", ["locale"] = "en", ["fields"] = new JsonObject() };
        var entry = Exported(schema, create, hostSet);
        var input = Input(
            "plain-id",
            entry,
            schema,
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["plain-id"] = before });

        var unit = PlanShells.Build(input);

        Assert.Null(unit.Key);
        Assert.Equal("plain-id", (string?)unit.CreateStep["id"]);
        var synthetic = Assert.Single(unit.Synthetics);
        Assert.Equal("plain-id", (string?)synthetic.Step["set"]);
    }

    [Fact]
    public void Build_switches_a_plan_locale_the_host_lacks_and_keeps_a_matching_named_parent_path()
    {
        var schema = Schema(localized: true);
        var create = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "en",
            ["parent"] = "parent-id",
            ["fields"] = new JsonObject { ["title"] = "Host" },
        };
        var before = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "nb",
            ["parent"] = new JsonObject { ["path"] = "/about" },
            ["after"] = new JsonObject { ["$key"] = "prev" },
            ["fields"] = new JsonObject(),
        };
        var entry = Exported(schema, create);
        var input = Input(
            "a-id",
            entry,
            schema,
            keyOf: new Dictionary<string, string>(StringComparer.Ordinal) { ["a-id"] = "article-a", ["parent-id"] = "parent-key" },
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["a-id"] = before },
            parentMatches: true);

        var unit = PlanShells.Build(input);

        Assert.True(unit.LocaleChanged);
        Assert.Equal("en", (string?)unit.CreateStep["locale"]);
        Assert.Equal("en", unit.CreateLocale);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"path":"/about"}"""), unit.CreateStep["parent"]));
        Assert.False(unit.CreateStep.ContainsKey("after"));
    }

    [Fact]
    public void Build_keeps_the_host_locale_and_writes_no_id_when_the_key_derives_it()
    {
        var schema = Schema(localized: false);
        var key = "article-a";
        var id = DeterministicIds.Create(Namespace, key).ToString();
        var create = new JsonObject
        {
            ["create"] = "article",
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["title"] = "Host" },
        };
        var entry = Exported(schema, create);
        var input = Input(
            id,
            entry,
            schema,
            keyOf: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = key });

        var unit = PlanShells.Build(input);

        Assert.Null(unit.Before);
        Assert.Equal(key, unit.Key);
        Assert.False(unit.CreateStep.ContainsKey("id"));
        Assert.Equal("nb", (string?)unit.CreateStep["locale"]);
    }

    [Fact]
    public void Build_writes_the_plain_parent_id_when_a_named_path_parent_no_longer_matches()
    {
        var schema = Schema(localized: true);
        var create = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "en",
            ["parent"] = "parent-id",
            ["fields"] = new JsonObject { ["title"] = "Host" },
        };
        var before = new JsonObject
        {
            ["create"] = "article",
            ["key"] = "a",
            ["locale"] = "en",
            ["parent"] = new JsonObject { ["path"] = "/about" },
            ["fields"] = new JsonObject(),
        };
        var entry = Exported(schema, create);
        var input = Input(
            "a-id",
            entry,
            schema,
            keyOf: new Dictionary<string, string>(StringComparer.Ordinal) { ["a-id"] = "article-a" },
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["a-id"] = before },
            parentMatches: false);

        var unit = PlanShells.Build(input);

        Assert.Equal("parent-id", (string?)unit.CreateStep["parent"]);
        Assert.IsNotType<JsonObject>(unit.CreateStep["parent"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_fills_a_missing_set_target_from_the_key_or_id(bool withKey)
    {
        var schema = Schema(localized: false);
        const string id = "plain-id";
        var create = new JsonObject { ["create"] = "article", ["locale"] = "en", ["fields"] = new JsonObject() };
        var before = new JsonObject { ["create"] = "article" };
        var originalSet = new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["title"] = "Plan nb" },
        };
        var entry = Exported(schema, create);
        var input = Input(
            id,
            entry,
            schema,
            keyOf: withKey ? new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "article-key" } : null,
            originals: new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { [id] = before },
            originalSetsByEntry: new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase) { [id] = [originalSet] });

        var unit = PlanShells.Build(input);

        var shell = Assert.Single(unit.OriginalSets);
        if (withKey)
        {
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "article-key" }, shell.Step["set"]));
        }
        else
        {
            Assert.Equal(id, (string?)shell.Step["set"]);
        }
        Assert.True(shell.HadFields);
    }
}
