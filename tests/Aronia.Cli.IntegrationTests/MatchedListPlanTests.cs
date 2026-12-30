using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>A matched list exported as a plan and applied in both languages makes no new items (issue 826, rule 16).</summary>
public sealed class MatchedListPlanTests
{
    private static JsonObject Input(string key, string label, string name) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = label, ["name"] = name },
    };

    private static async Task<JsonNode> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task A_matched_list_exported_as_a_plan_applies_in_both_languages_without_making_new_items()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>());
        var created = await SendAsync(source.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en", "inv-a")),
            },
        }, HttpStatusCode.Created);
        var id = (string)created["entry"]!["id"]!;
        await SendAsync(source.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")),
            },
        }, HttpStatusCode.Created);

        using var from = new CliSession(source);
        await from.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(from.Home, "export")).FullName;
        var exported = (await from.RunAsync("export", id, "-o", folder)).Ok();
        Assert.Equal(2, (int)exported.Data!["steps"]!);

        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>());
        using var to = new CliSession(target);
        await to.LoginAsync();
        var applied = (await to.RunAsync("apply", Path.Combine(folder, "plan.yaml"))).Ok();
        var changeset = (string)applied.Data!["changeset"]!;

        foreach (var (locale, label) in new[] { ("en", "A en"), ("nb", "A nb") })
        {
            var entry = await SendAsync(target.Authoring, HttpMethod.Get, $"entries/{id}?locale={locale}&changeset={changeset}", null, HttpStatusCode.OK);
            var inputs = entry["fields"]!["inputs"]!.AsArray();
            Assert.Equal(["a"], inputs.Select(i => (string?)i!["key"]));
            Assert.Equal(label, (string?)inputs[0]!["fields"]!["label"]);
        }
    }
}
