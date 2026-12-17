using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;
using static Aronia.IntegrationTests.RunningHostTests;

namespace Aronia.IntegrationTests;

/// <summary>
/// A field's rules in the documents of webhook deliveries, sent and shown (docs/spec/10-platform.md#documents-in-deliveries-m18-b):
/// under its earlier keys, in plain objects and lists of them, in components (rich text's included) and in expanded references.
/// </summary>
public sealed class WebhookFieldRuleTests
{
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Rule(JsonObject field) => field["requiresPermission"] = "SeoPermission";

    private static JsonObject ObjectField(JsonObject manifest, string name, string key) =>
        (JsonObject)manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    /// <summary>Renames fields at every depth and asks a permission for them.</summary>
    private static void Edit(JsonObject manifest)
    {
        foreach (var (type, from, to) in new[] { ("article", "summary", "lead"), ("author", "handle", "nick"), ("hero", "headline", "line"), ("category", "name", "caption") })
        {
            Rename(manifest, type, from, to);
            Rule(Field(manifest, type, to));
        }
        SchemaPlanTests.Type(manifest, "hero")["titleField"] = "line";
        SchemaPlanTests.Type(manifest, "category")["titleField"] = "caption";
        Rule(Field(manifest, "category", "slug"));
        // A key that was another field's, and is one's own.
        var own = (JsonObject)Field(manifest, "author", "internalNote").DeepClone();
        own["key"] = "handle";
        Fields(manifest, "author").Add((JsonNode)own);
        Rule(ObjectField(manifest, "SeoMeta", "title"));
        var target = ObjectField(manifest, "LinkItem", "target");
        target["key"] = "aim";
        target["renamedFrom"] = new JsonArray("target");
        Rule(target);
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "hooks",
            ["Aronia:Access:Roles:hooks:0"] = "content.read",
            ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
        });

    private static async Task<string> WebhookAsync(HttpClient client, string type, string? select = null)
    {
        var body = new JsonObject
        {
            ["name"] = $"{type} {Guid.NewGuid():N}", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray(type), ["include"] = "document",
        };
        if (select is not null)
        {
            body["select"] = select;
        }
        return (string)(await client.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    /// <summary>The documents of a webhook's deliveries as <paramref name="client"/> is shown them, oldest first, once there are <paramref name="count"/>.</summary>
    private static async Task<List<JsonObject>> BodiesAsync(AroniaTestHost host, HttpClient client, string webhook, int count)
    {
        for (var i = 0; ; i++)
        {
            var bodies = (await client.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => d!["payload"]!["data"]!["document"]?["body"]).OfType<JsonObject>().Reverse().ToList();
            if (bodies.Count >= count)
            {
                return bodies;
            }
            Assert.True(i < 300, $"{count} deliveries are dispatched");
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            await Task.Delay(25, Ct);
        }
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static JsonObject Content(string key) =>
        Json($$"""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "component", "attrs": { "key": "r1", "componentType": "hero", "fields": { "{{key}}": "ruled line" } } } ] }""");

    [Fact]
    public async Task A_fields_rule_holds_under_each_of_its_keys_and_at_every_depth()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var first = await StartAsync();
        // Deliveries stored before the model changed: each field under the key it had.
        var (before, beforePages) = (await WebhookAsync(first.Authoring, "article", "*,author{*}"), await WebhookAsync(first.Authoring, "landingPage"));
        first.Clock.Advance(TimeSpan.FromSeconds(1));
        var author = (await first.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari", ["handle"] = "Her handle" } })).Entry.Id;
        await first.PublishAsync(author);
        var root = await Entries.CreateAndPublishAsync(first, Entries.Article("root", "Root", author.ToString(), extra: new JsonObject
        {
            ["summary"] = "ruled summary",
            ["social"] = Json("""{ "title": "ruled title", "noIndex": true }"""),
            ["sections"] = JsonNode.Parse("""[ { "key": "h1", "type": "hero", "fields": { "headline": "ruled line" } } ]"""),
        }));
        var page = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["content"] = Content("headline"),
            ["links"] = JsonNode.Parse("""[ { "key": "l1", "fields": { "label": "One", "target": { "kind": "external", "href": "https://example.com/ruled" } } } ]"""),
            ["extra"] = Json("""{ "type": "hero", "fields": { "line": "free form" } }"""),
        }));
        await BodiesAsync(first, first.Authoring, before, 1);
        await BodiesAsync(first, first.Authoring, beforePages, 1);

        await using var host = await Versioned.StartAsync(first, "sha256:newer", Edit);
        using var viewer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], Ct));
        var (after, afterPages) = (await WebhookAsync(viewer, "article", "*,author{*}"), await WebhookAsync(viewer, "landingPage"));
        var category = await WebhookAsync(viewer, "product", "*,category{*}");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        await host.PublishAsync(Guid.Parse(root));
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["set"] = new JsonObject { ["content"] = Content("line") },
        })).Expect(HttpStatusCode.OK);
        await host.PublishAsync(Guid.Parse(page));

        foreach (var (webhook, count) in new[] { (before, 1), (after, 1) })
        {
            var body = (await BodiesAsync(host, viewer, webhook, count))[0];
            Assert.DoesNotContain("ruled", body.ToJsonString(), StringComparison.Ordinal);
            var fields = (JsonObject)body["fields"]!;
            Assert.False(fields.ContainsKey("summary"));
            Assert.False(fields.ContainsKey("lead"));
            Assert.Equal(["key", "type", "fields"], fields["sections"]![0]!.AsObject().Select(f => f.Key).Where(k => k is not "sys"));
            Assert.False(fields["social"]!.AsObject().ContainsKey("metaTitle"));
            Assert.Equal("Kari", (string?)fields["author"]!["fields"]!["name"]);
            Assert.False(fields["author"]!["fields"]!.AsObject().ContainsKey("nick"));
        }
        // A key another field has as its own stays, with that field's value.
        Assert.True((await BodiesAsync(host, viewer, after, 1))[0]["fields"]!["author"]!["fields"]!.AsObject().ContainsKey("handle"));
        foreach (var webhook in new[] { beforePages, afterPages })
        {
            var body = (await BodiesAsync(host, viewer, webhook, 1))[0];
            Assert.DoesNotContain("ruled", body.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal("One", (string?)body["fields"]!["links"]![0]!["fields"]!["label"]);
            Assert.Equal("r1", (string?)body["fields"]!["content"]!["content"]![0]!["attrs"]!["key"]);
            // A json field's content is nobody's type.
            Assert.Equal("free form", (string?)body["fields"]!["extra"]!["fields"]!["line"]);
        }

        // Whoever has the permission is shown them all.
        var whole = (await BodiesAsync(host, host.Authoring, before, 1))[0].ToJsonString();
        Assert.All(["ruled summary", "ruled title", "ruled line"], value => Assert.Contains(value, whole, StringComparison.Ordinal));

        // A path that takes a segment from another entry's field goes by that field's rule.
        var shelf = (await host.ExecuteAsync(new CreateEntry { Type = "category", Target = "shared", Locale = "en", Fields = new JsonObject { ["caption"] = "ruled shelf", ["slug"] = "ruled-slug" } })).Entry.Id;
        await host.PublishAsync(shelf);
        var product = await host.ExecuteAsync(new CreateEntry
        {
            Type = "product", Site = "main", Target = "shared", Fields = new JsonObject { ["name"] = "Jar", ["slug"] = "jar", ["category"] = new JsonObject { ["id"] = shelf.ToString() } },
        });
        await host.PublishAsync(product.Entry.Id);
        var sold = (await BodiesAsync(host, viewer, category, 1))[0];
        Assert.Equal("Jar", (string?)sold["sys"]!["title"]);
        Assert.DoesNotContain("ruled", sold.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_delivery_names_the_personal_data_it_is_shown_without()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var webhook = await WebhookAsync(host.Authoring, "author");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var author = (await host.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari", ["email"] = "Her email" } })).Entry.Id;
        await host.PublishAsync(author);
        Assert.Equal("Her email", (string?)(await BodiesAsync(host, host.Authoring, webhook, 1))[0]["fields"]!["email"]);

        var actor = Actor.LocalDeveloper("test") with { WithholdsPersonalData = true };
        var shown = await host.Executor.ExecuteAsync(new ListDeliveries { Webhook = Guid.Parse(webhook), Payloads = true }, new ExecutionOptions(actor), Ct);
        var body = (JsonObject)shown.Items[0].Payload!["data"]!["document"]!["body"]!;
        Assert.False(body["fields"]!.AsObject().ContainsKey("email"));
        Assert.Equal(["email"], body["withheld"]!.AsArray().Select(k => (string?)k));
    }
}
