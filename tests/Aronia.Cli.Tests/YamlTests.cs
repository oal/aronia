using System.Text.Json.Nodes;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>The YAML subset plan files use (Aronia.Cli.Plans.Yaml), and the writer export uses reading back to the same JSON.</summary>
public sealed class YamlTests
{
    [Fact]
    public void Reads_block_and_flow_collections_scalars_and_block_text()
    {
        var node = Yaml.Parse("""
            # a comment
            version: 1
            namespace: 6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c
            publish: false
            ratio: 0.5
            nothing: ~
            date: 2027-03-01
            quoted: "a: b # not a comment\n"
            single: 'it''s'
            steps:
              - create: author
                key: kari
                fields: { name: Kari Nordmann, tags: [a, b], ref: { $key: kari } }
              - set: { $key: kari }
                fields:
                  bio: |
                    Line one
                    Line two
                  folded: >-
                    One
                    sentence.
            list:
            - x
            - y   # trailing comment
            """, "test.yaml")!;
        var expected = JsonNode.Parse("""
            {"version":1,"namespace":"6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c","publish":false,"ratio":0.5,"nothing":null,"date":"2027-03-01",
             "quoted":"a: b # not a comment\n","single":"it's",
             "steps":[{"create":"author","key":"kari","fields":{"name":"Kari Nordmann","tags":["a","b"],"ref":{"$key":"kari"}}},
                      {"set":{"$key":"kari"},"fields":{"bio":"Line one\nLine two\n","folded":"One sentence."}}],
             "list":["x","y"]}
            """);
        Assert.Equal(expected!.ToJsonString(), node.ToJsonString());
    }

    [Fact]
    public void The_sample_seed_plan_parses()
    {
        var plan = Yaml.Parse(File.ReadAllText(Repo.PathOf("samples", "seed", "plan.yaml")), "plan.yaml")!;
        Assert.Equal(1, (int)plan["version"]!);
        Assert.True((bool)plan["publish"]!);
        var steps = plan["steps"]!.AsArray();
        var layering = steps.Single(s => (string?)s!["key"] == "autumn-layering")!;
        Assert.Equal("2026-10-14", (string?)layering["fields"]!["publishedOn"]);
        Assert.Equal("The base layer", (string?)layering["fields"]!["body"]!["content"]![2]!["content"]![0]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("Ingrid Haugland", (string?)layering["fields"]!["body"]!["content"]![3]!["attrs"]!["fields"]!["attribution"]);
        var ridge = steps.Single(s => (string?)s!["key"] == "ridge-run")!;
        Assert.Equal("Tor's watch", (string?)ridge["fields"]!["factBox"]!["fields"]!["source"]!["name"]);
        Assert.Null(ridge["fields"]!["factBox"]!["fields"]!["source"]!["link"]);
        var tent = steps.Single(s => (string?)s!["key"] == "tent-field-test")!;
        Assert.Equal("Field test: the Skjold 2 tent", (string?)tent["fields"]!["heading"]);
    }

    /// <summary>Texts that a YAML reader could take for something else than themselves.</summary>
    private static readonly string[] Awkward =
    [
        "", " ", " lead", "trail ", "a\"b", "\"", "\"quoted\"", "'", "it's", "'single'", "a\\b", "\\", "a: b", "a:", ":a", "a:b", "#", "a #b", "a#b",
        "null", "Null", "~", "true", "False", "yes", "no", "on", "1", "-1", "+1", "1.5", ".5", "1e3", "0x1F", "0o17", "Infinity", "NaN", ".inf", "1_000",
        "- a", "-", "?", "? a", "[a]", "{a}", "]", "}", "a]b", "a}b", "[", "{", "a, b", "|", ">", "&a", "*a", "!a", "%a", "@a", "`a", "---", "...",
        "a\nb", "a\nb\n", "\nb", "a\n\nb", "a\n  \nb", "a\tb", "\ta", "a\rb", "a\r\nb", "a\0b", "a\u0001b", "a\u007fb", "a\u0085b", "a\u00a0b", "\u00a0", "a\u2028b",
        "\ufeff", "a\ufeff", "😀", "a 😀: #\"", "Å \u00e6",
    ];

    [Fact]
    public void Keys_and_values_written_read_back_as_they_were()
    {
        var failures = new List<string>();
        foreach (var text in Awkward)
        {
            var other = new JsonObject { [text] = text, ["a"] = 1 };
            JsonObject[] documents =
            [
                // In a block mapping, a flow mapping, a list, a flow list and a list item's mapping.
                new() { [text] = "v", ["k"] = text },
                new() { ["flow"] = new JsonObject { [text] = text } },
                new() { ["list"] = new JsonArray(text, "x") },
                new() { ["outer"] = new JsonObject { [text] = "x", ["y"] = new JsonArray(text, "z") } },
                new() { ["items"] = new JsonArray(other, new JsonArray(text)) },
                new() { [text] = new JsonObject { [text] = new JsonArray(new JsonObject { [text] = text }) } },
                new() { [text] = new JsonArray(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27) },
            ];
            foreach (var document in documents)
            {
                var yaml = YamlWriter.Write(document);
                try
                {
                    if (Yaml.Parse(yaml, "plan.yaml")?.ToJsonString() != document.ToJsonString())
                    {
                        failures.Add($"{JsonValue.Create(text).ToJsonString()} read back otherwise: {yaml}");
                    }
                }
                catch (CliProblemException e)
                {
                    failures.Add($"{JsonValue.Create(text).ToJsonString()}: {e.Problem.Message}: {yaml}");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Theory]
    [InlineData("a: &anchor 1", "Anchors")]
    [InlineData("a: [1, 2", "unclosed '['")]
    [InlineData("a: 1\n  b: 2", "indented more")]
    [InlineData("a: 1\na: 2", "appears twice")]
    [InlineData("{ \"version\": 1,\n  \"steps\": [] }", "A plan written as JSON goes in a .json file.")]
    public void Refuses_what_it_doesnt_read_with_the_line(string yaml, string message)
    {
        var problem = Assert.Throws<CliProblemException>(() => Yaml.Parse(yaml, "plan.yaml")).Problem;
        Assert.Equal("badPlan", problem.Reason);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
        Assert.StartsWith("plan.yaml:", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void What_the_writer_writes_reads_back_as_the_same_json()
    {
        var json = JsonNode.Parse("""
            {"version":1,"steps":[{"create":"article","id":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","fields":{"heading":"Hello: world #1","count":3,"flag":true,
              "empty":{},"none":[],"nothing":null,"number-like":"42","bool-like":"true","multi":"one\ntwo","quote":"\"q\"","unicode":"Hei på deg",
              "list":[{"key":"a","fields":{"label":"A"}},["x",1],"- dash"],"doc":{"type":"doc","content":[{"type":"text","text":"x"}]}}}],"publish":false}
            """)!;
        var yaml = YamlWriter.Write(json);
        Assert.Equal(json.ToJsonString(), Yaml.Parse(yaml, "export.yaml")!.ToJsonString());
    }

    /// <summary>Fixtures in tests/fixtures/yaml: each <c>name.json</c> is what js-yaml 4.3.2 (core schema) reads from <c>name.yaml</c>.</summary>
    public static TheoryData<string> Fixtures() => [.. Directory.GetFiles(Repo.PathOf("tests", "fixtures", "yaml"), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Order()];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Reads_the_fixtures_as_js_yaml_does(string name)
    {
        var folder = Repo.PathOf("tests", "fixtures", "yaml");
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, name + ".json")));
        var actual = Yaml.Parse(File.ReadAllText(Path.Combine(folder, name + ".yaml")), name + ".yaml");
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}: expected {expected?.ToJsonString()}, got {actual?.ToJsonString()}");
    }

    [Theory]
    [InlineData("err-tab", "A tab indents this line")]
    [InlineData("err-two-documents", "A second YAML document")]
    [InlineData("err-multiline-plain", "needs | or >")]
    [InlineData("err-unclosed", "An unclosed quoted string")]
    [InlineData("err-short-escape", "4 hex digits")]
    [InlineData("err-unknown-escape", "isn't a YAML escape")]
    public void Refuses_the_error_fixtures_with_a_clear_message(string name, string message)
    {
        var path = Repo.PathOf("tests", "fixtures", "yaml", name + ".yaml");
        var problem = Assert.Throws<CliProblemException>(() => Yaml.Parse(File.ReadAllText(path), name + ".yaml")).Problem;
        Assert.Equal("badPlan", problem.Reason);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[")]
    [InlineData("{a: ")]
    public void Deep_nesting_is_a_typed_error_not_a_stack_overflow(string open)
    {
        var flow = "a: " + string.Concat(Enumerable.Repeat(open, 100_000));
        Assert.Contains("nest deeper", Assert.Throws<CliProblemException>(() => Yaml.Parse(flow, "deep.yaml")).Problem.Message, StringComparison.Ordinal);
        var block = string.Concat(Enumerable.Range(0, 2_000).Select(i => new string(' ', i * 2) + "k:\n")) + new string(' ', 4_000) + "v: 1\n";
        Assert.Contains("nest deeper", Assert.Throws<CliProblemException>(() => Yaml.Parse(block, "deep.yaml")).Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Block_values_are_plain_where_only_flow_would_misread_them()
    {
        var json = JsonNode.Parse("""
            {"summary":"One id, one variant, each published on its own.","title":"Content types in C#","brackets":"a [b] {c}",
             "comment":"a #b","colon":"a: b","lead":"[x]","related":[{"$key":"a"},{"$key":"b"}],"tags":["a, b","C#"]}
            """)!;
        var yaml = YamlWriter.Write(json);
        Assert.Contains("summary: One id, one variant, each published on its own.\n", yaml, StringComparison.Ordinal);
        Assert.Contains("title: Content types in C#\n", yaml, StringComparison.Ordinal);
        Assert.Contains("brackets: a [b] {c}\n", yaml, StringComparison.Ordinal);
        Assert.Contains("comment: \"a #b\"\n", yaml, StringComparison.Ordinal);
        Assert.Contains("colon: \"a: b\"\n", yaml, StringComparison.Ordinal);
        Assert.Contains("lead: \"[x]\"\n", yaml, StringComparison.Ordinal);
        Assert.Contains("related: [{ $key: a }, { $key: b }]\n", yaml, StringComparison.Ordinal);
        Assert.Contains("tags: [\"a, b\", \"C#\"]\n", yaml, StringComparison.Ordinal);
        Assert.Equal(json.ToJsonString(), Yaml.Parse(yaml, "export.yaml")!.ToJsonString());
    }

    [Fact]
    public void Multi_line_text_is_a_literal_block_and_reads_back_the_same()
    {
        var json = new JsonObject
        {
            ["markdown"] = "## Intro\n\nSome *text*: with # and \"quotes\".\n\n    indented code\n- item",
            ["trailing"] = "line one\nline two\n",
            ["steps"] = new JsonArray(new JsonObject { ["body"] = "a\n\nb" }, "x\ny"),
            ["quoted"] = new JsonArray(" lead\nx", "x\n\n", "tab\tx\ny", "x\n  \ny", "😀\nx"),
        };
        var yaml = YamlWriter.Write(json);
        Assert.Contains("markdown: |-\n  ## Intro\n\n  Some *text*", yaml, StringComparison.Ordinal);
        Assert.Contains("trailing: |\n  line one\n  line two\n", yaml, StringComparison.Ordinal);
        Assert.Contains("  - body: |-\n      a\n\n      b\n  - |-\n    x\n    y\n", yaml, StringComparison.Ordinal);
        Assert.Equal(json.ToJsonString(), Yaml.Parse(yaml, "export.yaml")!.ToJsonString());
    }

    [Theory]
    // { k: … } takes 7 characters around its value, [ … ] takes 2, and a mapping in a list both.
    [InlineData("""{"v":{"k":"*"}}""", 53)]
    [InlineData("""{"v":{"k":"*","n":null}}""", 44)]
    [InlineData("""{"v":["*"]}""", 58)]
    [InlineData("""{"v":["a",1,"*"]}""", 52)]
    [InlineData("""{"v":[{"k":"*"}]}""", 51)]
    public void A_collection_goes_on_one_line_up_to_sixty_characters(string json, int longest)
    {
        string Write(string text) => YamlWriter.Write(JsonNode.Parse(json.Replace("*", text, StringComparison.Ordinal)));
        var fits = Write(new string('x', longest));
        Assert.Equal("v: ".Length + 60 + 1, fits.Length);
        Assert.Equal(1, fits.Count(c => c == '\n'));
        Assert.True(Write(new string('x', longest + 1)).Count(c => c == '\n') > 1);
        // Quoted, a value is two characters longer.
        Assert.Equal(1, Write("," + new string('x', longest - 3)).Count(c => c == '\n'));
        Assert.True(Write("," + new string('x', longest - 2)).Count(c => c == '\n') > 1);
    }

    [Theory]
    [InlineData("""{"v":{"a":1,"b":2,"c":3}}""", "v: { a: 1, b: 2, c: 3 }\n")]
    [InlineData("""{"v":{"a":1,"b":2,"c":3,"d":4}}""", "v:\n  a: 1\n  b: 2\n  c: 3\n  d: 4\n")]
    [InlineData("""{"v":{"a":{}}}""", "v:\n  a: {}\n")]
    [InlineData("""{"v":[{}]}""", "v:\n  - {}\n")]
    [InlineData("""{"v":[[1]]}""", "v:\n  - [1]\n")]
    [InlineData("""{"v":["a\nb"]}""", "v:\n  - |-\n    a\n    b\n")]
    public void What_isnt_short_scalars_goes_on_lines_of_its_own(string json, string yaml) => Assert.Equal(yaml, YamlWriter.Write(JsonNode.Parse(json)));

    [Fact]
    public void Control_characters_and_unicode_round_trip_through_export()
    {
        var json = new JsonObject
        {
            ["controls"] = string.Concat(Enumerable.Range(0, 32).Select(i => (char)i)) + "\u007f\u0085\u2028\u2029",
            ["escapes"] = "\b\f\"\\/",
            ["unicode"] = "Hei på deg 😀",
            ["lone"] = "\ud800x",
        };
        var yaml = YamlWriter.Write(json);
        Assert.Contains("Hei på deg 😀", yaml, StringComparison.Ordinal);
        Assert.Equal(json.ToJsonString(), Yaml.Parse(yaml, "export.yaml")!.ToJsonString());
    }
}
