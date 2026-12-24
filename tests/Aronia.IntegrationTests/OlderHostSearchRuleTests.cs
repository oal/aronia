using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Search rules an older host reads by both models (docs/spec/02-architecture.md#hosts-on-an-older-model): a rule only
/// its own model has must still keep field text out of snippets, as must one only the applied model has.
/// </summary>
public sealed class OlderHostSearchRuleTests
{
    private const string Kari = "kari@example.com";
    private const string Secret = "Zebrahiddensecret";
    private const string Article = "hidden";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() => EditedModel.StartAsync(new Dictionary<string, string?>
    {
        [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
    });

    private static JsonObject Field(JsonObject manifest, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, "article")["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static void SetRule(JsonObject manifest, string rule, bool on)
    {
        // A permission rule hides the nested fields of the field that needs it (SearchRules.Build): social holds SeoMeta.Title.
        var field = Field(manifest, rule == "permission" ? "social" : "summary");
        switch (rule)
        {
            case "visibility":
                if (on) field["visibility"] = new JsonArray("members"); else field.Remove("visibility");
                break;
            case "permission":
                if (on) field["requiresPermission"] = "SeoPermission"; else field.Remove("requiresPermission");
                break;
            case "personal":
                if (on) field["personalData"] = true; else field.Remove("personalData");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(rule));
        }
    }

    private static async Task ApplyAsync(AroniaTestHost host, JsonObject source, Action<JsonObject> edit)
    {
        var manifest = (JsonObject)source.DeepClone();
        edit(manifest);
        manifest["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            manifest.ToJsonString());
        await host.Services.GetRequiredService<SchemaFollower>().FollowAsync(Ct);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
    }

    private static Actor Editor(AroniaTestHost host) =>
        Actor.ForUser(Kari, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"]);

    private static Actor Assistant(AroniaTestHost host) =>
        Editor(host) with { Agent = true, Assistant = true, WithholdsPersonalData = true };

    private static void AssertSnippetSafe(JsonObject item, Action<string> assert)
    {
        if (item["meta"]?["snippet"]?["text"] is { } text)
        {
            assert(text.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("visibility", true)]
    [InlineData("visibility", false)]
    [InlineData("permission", true)]
    [InlineData("permission", false)]
    [InlineData("personal", true)]
    [InlineData("personal", false)]
    public async Task Public_search_and_authoring_search_enforce_the_rule_from_either_model(string rule, bool onlyHostModel)
    {
        // "Only host model": the host's code declares the rule and the applied manifest removed it. "Only applied":
        // the host's code has no rule and the applied manifest added it.
        EditedModel.Use(m => SetRule(m, rule, onlyHostModel));
        var source = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var extra = rule == "permission"
            ? new JsonObject { ["social"] = new JsonObject { ["title"] = Secret } }
            : new JsonObject { ["summary"] = Secret };
        await Entries.CreateAndPublishAsync(host, Entries.Article("hidden", "Visible title", author, parent: root, extra: extra));
        await ApplyAsync(host, source, m => SetRule(m, rule, !onlyHostModel));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

        // Public search: visibility and permission rules keep the text out of an anonymous snippet. Personal data is
        // not a public-read restriction, so public search still serves it; its rule is exercised for the assistant below.
        var publicReply = (await host.Query.GetJson($"search?site=docs&type=article&q={Secret}&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        if (rule == "personal")
        {
            Assert.Contains(publicReply.Json["items"]!.AsArray(), item =>
                item!["meta"]!["snippet"]!["text"]!.GetValue<string>().Contains(Secret, StringComparison.Ordinal));
        }
        else
        {
            foreach (var item in publicReply.Json["items"]!.AsArray())
            {
                AssertSnippetSafe(item!.AsObject(), text => Assert.DoesNotContain(Secret, text, StringComparison.Ordinal));
            }
        }

        // Authoring search reads the draft index: run as an editor and as the assistant actor (an editor may see
        // personal data; only the assistant withholds it).
        foreach (var actor in rule == "personal" ? [Assistant(host)] : new[] { Editor(host), Assistant(host) })
        {
            var found = await host.Executor.ExecuteAsync(new SearchEntries { Q = Secret, Type = ["article"], Site = "docs", Limit = 50 },
                new ExecutionOptions(actor), Ct);
            foreach (var item in found.Items)
            {
                Assert.DoesNotContain(Secret, item.Snippet.Text, StringComparison.Ordinal);
            }
        }
    }
}
