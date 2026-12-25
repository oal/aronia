using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Skill;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>set</c> and <c>create</c> field values (docs/spec/08-agents.md#commands-outline): JSON for a list of plain
/// records, and every kind in the values table read as the value it names.
/// </summary>
public sealed class FieldValueCommandTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<MainSite>());

    private static JsonArray Links(CliRun run) =>
        run.Ok().Data!["entry"]!["fields"]!["links"]!.AsArray();

    [Fact]
    public async Task Set_and_create_write_a_list_of_plain_records_inline_from_a_file_and_empty()
    {
        await using var host = await StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "links.json");
        File.WriteAllText(file, """[{"fields":{"label":"From file"}}]""");

        var created = await cli.RunAsync("create", "landingPage", "slug=inline", "heading=Inline", "publishedOn=2027-03-01",
            """links=[{"key":"a1","fields":{"label":"Inline"}}]""", "--shared");
        var id = (string)created.Ok().Data!["entry"]!["id"]!;
        Assert.Equal("Inline", (string?)Links(created).Single()!["fields"]!["label"]);
        Assert.Equal("a1", (string?)Links(created).Single()!["key"]);

        var createdFromFile = await cli.RunAsync("create", "landingPage", "slug=file", "heading=File", "publishedOn=2027-03-01",
            $"links=@{file}", "--shared");
        Assert.Equal("From file", (string?)Links(createdFromFile).Single()!["fields"]!["label"]);

        var createdEmpty = await cli.RunAsync("create", "landingPage", "slug=empty", "heading=Empty", "publishedOn=2027-03-01",
            "links=[]", "--shared");
        Assert.Empty(Links(createdEmpty));

        var setInline = await cli.RunAsync("set", id, """links=[{"key":"a1","fields":{"label":"Edited"}}]""", "--shared");
        Assert.Equal("Edited", (string?)Links(setInline).Single()!["fields"]!["label"]);
        var setFromFile = await cli.RunAsync("set", id, $"links=@{file}", "--shared");
        Assert.Equal("From file", (string?)Links(setFromFile).Single()!["fields"]!["label"]);
        Assert.Empty(Links(await cli.RunAsync("set", id, "links=[]", "--shared")));
        (await cli.RunAsync("set", id, """links=[{"key":"b1","fields":{"label":"Again"}}]""", "--shared")).Ok();
        Assert.Empty(Links(await cli.RunAsync("set", id, "links=", "--shared")));
    }

    [Fact]
    public async Task Malformed_json_for_a_list_of_plain_records_is_a_cli_error_before_a_write()
    {
        await using var host = await StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var id = (string)(await cli.RunAsync("create", "landingPage", "slug=base", "heading=Base", "publishedOn=2027-03-01", "--shared"))
            .Ok().Data!["entry"]!["id"]!;

        var beforeSet = cli.Requests.Count;
        var set = await cli.RunAsync("set", id, "links=[not json", "--shared");
        Assert.Equal(1, set.Exit);
        Assert.Equal(("usage", "badInput"), ((string?)set.Problem["code"], (string?)set.Problem["reason"]));
        Assert.Contains("links: isn't valid JSON", (string?)set.Problem["message"], StringComparison.Ordinal);
        Assert.All(cli.Requests.Skip(beforeSet), r => Assert.StartsWith("GET ", r, StringComparison.Ordinal));

        var beforeCreate = cli.Requests.Count;
        var create = await cli.RunAsync("create", "landingPage", "slug=bad", "heading=Bad", "publishedOn=2027-03-01", "links=[not json", "--shared");
        Assert.Equal(1, create.Exit);
        Assert.Equal(("usage", "badInput"), ((string?)create.Problem["code"], (string?)create.Problem["reason"]));
        Assert.All(cli.Requests.Skip(beforeCreate), r => Assert.StartsWith("GET ", r, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_field_kind_in_the_values_table_has_a_rule_and_json_examples_reach_the_host_as_json()
    {
        // ref and blob are read as text by design: the CLI documents references as ids, and their JSON examples
        // (with $key and $blob) are plan values the CLI doesn't resolve.
        var textOnly = new HashSet<string>(StringComparer.Ordinal) { "ref", "blob" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in FieldValueTable.Rows)
        {
            foreach (var example in row.Examples)
            {
                seen.Add(example.Kind);
                var value = FieldValues.Value(example.Kind, example.Json, markdown: false, html: false, path: example.Kind);
                Assert.NotNull(value);
                var trimmed = example.Json.TrimStart();
                if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) && !textOnly.Contains(example.Kind))
                {
                    Assert.True(value is JsonObject or JsonArray, $"'{example.Kind}' ({example.Name}) sent '{example.Json}' as {value!.GetType().Name}.");
                }
            }
        }
        var kinds = Enum.GetValues<FieldKind>().Select(kind => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..]).ToList();
        Assert.All(textOnly, kind => Assert.Contains(kind, kinds));
        Assert.All(seen, kind => Assert.Contains(kind, kinds));
        Assert.All(kinds, kind => Assert.Contains(kind, seen));
        Assert.All(kinds, kind => Assert.Contains(kind, FieldValues.KnownKinds));
        // A kind from a newer host is sent as text, for the host to decide.
        var unknown = FieldValues.Value("notAKind", "x", markdown: false, html: false, path: "x");
        Assert.True(unknown is JsonValue textValue && textValue.TryGetValue<string>(out var text) && text == "x", unknown?.ToJsonString());
    }
}
