using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Media.NetVips;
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
    private static void Edit(JsonObject manifest) => Edit(manifest, reuses: true);

    private static void Edit(JsonObject manifest, bool reuses)
    {
        foreach (var (type, from, to) in new[] { ("article", "summary", "lead"), ("author", "handle", "nick"), ("hero", "headline", "line"), ("category", "name", "caption") })
        {
            Rename(manifest, type, from, to);
            Rule(Field(manifest, type, to));
        }
        SchemaPlanTests.Type(manifest, "hero")["titleField"] = "line";
        SchemaPlanTests.Type(manifest, "category")["titleField"] = "caption";
        Rule(Field(manifest, "category", "slug"));
        if (reuses)
        {
            // A key that was another field's, and is one's own.
            var own = (JsonObject)Field(manifest, "author", "internalNote").DeepClone();
            own["key"] = "handle";
            Fields(manifest, "author").Add((JsonNode)own);
        }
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

    private static async Task<string> WebhookAsync(HttpClient client, string type, string? select = null, string url = "http://127.0.0.1:9/hook")
    {
        var body = new JsonObject
        {
            ["name"] = $"{type} {Guid.NewGuid():N}", ["url"] = url, ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray(type), ["include"] = "document",
        };
        if (select is not null)
        {
            body["select"] = select;
        }
        return (string)(await client.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    /// <summary>The documents of a webhook's deliveries as <paramref name="client"/> is shown them, oldest first, of which there are at least <paramref name="count"/>.</summary>
    private static async Task<List<JsonObject>> BodiesAsync(AroniaTestHost host, HttpClient client, string webhook, int count)
    {
        // The dispatcher reads only below the oldest transaction open on the server, which other tests share.
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
        var bodies = (await client.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Select(d => d!["payload"]!["data"]!["document"]?["body"]).OfType<JsonObject>().Reverse().ToList();
        Assert.True(bodies.Count >= count, $"{count} deliveries are dispatched, found {bodies.Count}");
        return bodies;
    }

    /// <summary>Runs the sender until a request has reached each of <paramref name="paths"/>: an attempt that fails under load waits for its
    /// retry, so the clock moves past the first backoff between runs.</summary>
    private static async Task SendAsync(AroniaTestHost host, FakeReceiver receiver, params string[] paths)
    {
        var sender = host.Services.GetRequiredService<WebhookSender>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await sender.RunAsync(Ct);
            if (paths.All(path => receiver.Requests.Any(r => r.Path == path)))
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "the deliveries arrive");
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(100, Ct);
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

        // The renames first: their keys are free in the deploy after.
        await using (await Versioned.StartAsync(first, "sha256:renamed", m => Edit(m, reuses: false)))
        {
        }
        await using var host = await Versioned.StartAsync(first, "sha256:newer", Edit);
        using var viewer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], Ct));
        var (after, afterPages) = (await WebhookAsync(viewer, "article", "*,author{*}"), await WebhookAsync(viewer, "landingPage"));
        var category = await WebhookAsync(viewer, "product", "*,category{*}");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        await host.PublishAsync(Guid.Parse(root));
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["set"] = new JsonObject { ["content"] = Content("line"), ["heading"] = "Home again" },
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

    [Theory]
    [InlineData("alt")]
    [InlineData("decorative")]
    [InlineData("blob")]
    public async Task An_asset_stubs_values_follow_the_rules_of_the_fields_they_come_from(string ruled)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        var blobs = Directory.CreateTempSubdirectory("aronia-stubs-").FullName;
        try
        {
            await using var receiver = await FakeReceiver.StartAsync();
            await using var first = await AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips(),
                configuration: new Dictionary<string, string?>
                {
                    [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "hooks", ["Aronia:Access:Roles:hooks:0"] = "content.read", ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
                });
            await using var host = await Versioned.StartAsync(first, "sha256:ruled", manifest => Rule(Field(manifest, "image", ruled)));
            using var reader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], Ct));
            var webhook = await WebhookAsync(reader, "author", "*,portrait:card", receiver.Url("reader"));
            var whole = await WebhookAsync(host.Authoring, "author", "*,portrait:card", receiver.Url("whole"));
            host.Clock.Advance(TimeSpan.FromSeconds(1));

            var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(40, 30), "ruled-file.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
            await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET duration = $1 WHERE sha256 = $2", 12.5, sha);
            var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "image",
                ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["focalPoint"] = new JsonObject { ["x"] = 0.25, ["y"] = 0.5 } }, ["alt"] = "A lake", ["decorative"] = true },
            });
            await Entries.CreateAndPublishAsync(host, Entries.Author("Kari").Also(a => a["fields"]!["portrait"] = asset));
            await BodiesAsync(host, host.Authoring, webhook, 1);
            await BodiesAsync(host, host.Authoring, whole, 1);
            await SendAsync(host, receiver, "/reader", "/whole");

            JsonObject Sent(string path) => Json(receiver.Requests.Last(r => r.Path == "/" + path).Body)["data"]!["document"]!["body"]!["fields"]!["portrait"]!.AsObject();
            string[] file = ["url", "mediaType", "width", "height", "duration", "createdAt", "focalPoint", "presets"];
            var full = Sent("whole");
            Assert.Equal("A lake", (string?)full["alt"]);
            Assert.True((bool)full["decorative"]!);
            Assert.Equal("A lake", (string?)full["sys"]!["title"]);
            Assert.All(file, name => Assert.NotNull(full[name]));

            var stub = Sent("reader");
            Assert.Equal(asset, (string?)stub["id"]);
            Assert.Equal(ruled == "decorative" ? "A lake" : null, (string?)stub["sys"]!["title"]);
            Assert.Equal(ruled == "alt" ? null : "A lake", (string?)stub["alt"]);
            Assert.Equal(ruled == "decorative" ? null : true, (bool?)stub["decorative"]);
            Assert.All(file, name => Assert.Equal(ruled == "blob", stub[name] is null));
        }
        finally
        {
            Directory.Delete(blobs, recursive: true);
        }
    }

    [Fact]
    public async Task Each_attempt_to_send_a_document_goes_by_its_readers_rights_at_that_time()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:hooks:0"] = "content.read", ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage", ["Aronia:Access:Roles:hooks:2"] = "SeoPermission",
        });
        var service = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Hooks", ["roles"] = new JsonArray("hooks"), ["scopes"] = new JsonArray("admin", "content:read"),
        })).Expect(HttpStatusCode.Created).Json;
        using var hooks = host.CreateAuthoringClient((string)service["secret"]!);
        var webhook = await WebhookAsync(hooks, "article", "heading,seo", receiver.Url());
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("root", "Root", author, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Search title" } }));
        await BodiesAsync(host, host.Authoring, webhook, 1);

        async Task<JsonObject> SentAsync(AroniaTestHost from)
        {
            await from.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
            Assert.True(receiver.Requests.TryDequeue(out var sent), "it is sent");
            Assert.Empty(receiver.Requests);
            return (JsonObject)Json(sent.Body)["data"]!;
        }

        receiver.Status = 500;
        Assert.Equal("Search title", (string?)(await SentAsync(host))["document"]!["body"]!["fields"]!["seo"]!["title"]);

        // The sender's own retry, once the role has lost the field's permission.
        await using var restarted = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Access:Roles:hooks:2"] = "content.read" });
        restarted.Clock.Advance(TimeSpan.FromMinutes(2));
        var retried = (JsonObject)(await SentAsync(restarted))["document"]!["body"]!["fields"]!;
        Assert.Equal("Root", (string?)retried["heading"]);
        Assert.False(retried.ContainsKey("seo"));

        // Sent again by hand.
        receiver.Status = 204;
        var delivery = (string)(await restarted.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        (await restarted.Authoring.PostJson($"webhooks/deliveries/{delivery}/redeliver")).Expect(HttpStatusCode.OK);
        Assert.False((await SentAsync(restarted))["document"]!["body"]!["fields"]!.AsObject().ContainsKey("seo"));

        // A reader who can't act reads nothing.
        (await restarted.Authoring.PostJson($"tokens/{service["token"]!["id"]}/revoke")).Expect(HttpStatusCode.OK);
        (await restarted.Authoring.PostJson($"webhooks/deliveries/{delivery}/redeliver")).Expect(HttpStatusCode.OK);
        var without = await SentAsync(restarted);
        Assert.Null(without["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)without["documentReason"]);
    }

    private static async Task<string> PublicWebhookAsync(HttpClient client, string url)
    {
        var body = new JsonObject
        {
            ["name"] = $"public {Guid.NewGuid():N}", ["url"] = url, ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"),
            ["include"] = "document", ["select"] = "*,author{*},tags{*}", ["visibility"] = "public",
        };
        return (string)(await client.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    private static async Task<JsonObject> SentAsync(AroniaTestHost host, FakeReceiver receiver)
    {
        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        Assert.True(receiver.Requests.TryDequeue(out var sent), "it is sent");
        Assert.Empty(receiver.Requests);
        return (JsonObject)Json(sent.Body)["data"]!;
    }

    [Fact]
    public async Task Each_attempt_of_a_public_webhook_goes_by_what_the_public_reads_at_that_time()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var (author, top) = await Entries.DocsRootAsync(host);
        var inside = Entries.Article("inside", "Inside", author, parent: top);
        inside["visibility"] = new JsonArray("members");
        var linked = await Entries.CreateAndPublishAsync(host, inside);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await PublicWebhookAsync(host.Authoring, receiver.Url());
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (open, closed) = (await TagAsync(host, "Hiking"), await TagAsync(host, "Members corner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Root", author, parent: top, extra: new JsonObject
        {
            ["tags"] = new JsonArray(open, closed),
            ["body"] = Json($$"""
                { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
                  { "type": "text", "text": "Read more", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{linked}}" } } } ] } ] } ] }
                """),
        }));
        await BodiesAsync(host, host.Authoring, webhook, 1);
        static JsonNode? Link(JsonNode data) => data["document"]!["body"]!["fields"]!["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"];

        receiver.Status = 500;
        var first = await SentAsync(host, receiver);
        // A first send to an unchanged webhook is what dispatch stored: a rich-text link to an entry the public doesn't read included.
        var dispatched = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]![0]!["payload"]!["data"]!;
        Assert.True(JsonNode.DeepEquals(dispatched["document"], first["document"]), first["document"]!.ToJsonString());
        Assert.Equal(linked, (string?)Link(first)!["ref"]!["id"]);
        Assert.Equal(["Hiking", "Members corner"], first["document"]!["body"]!["fields"]!["tags"]!.AsArray().Select(t => (string?)t!["fields"]!["label"]));
        Assert.NotNull(first["payload"]);

        // The sender's own retry, once a tag is for members only: the article goes without it.
        (await host.Authoring.PostConfirmed($"entries/{closed}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        var retried = await SentAsync(host, receiver);
        var fields = retried["document"]!["body"]!["fields"]!.AsObject();
        Assert.Equal("Root", (string?)fields["heading"]);
        Assert.Equal([open], fields["tags"]!.AsArray().Select(t => (string?)t!["id"]));
        Assert.True(JsonNode.DeepEquals(Link(dispatched), Link(retried)), Link(retried)?.ToJsonString());
        Assert.DoesNotContain("corner", retried.ToJsonString(), StringComparison.Ordinal);

        // Sent again by hand, once the article itself is for members only: ids only, as at dispatch.
        receiver.Status = 204;
        (await host.Authoring.PostConfirmed($"entries/{root}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        var delivery = (string)(await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        (await host.Authoring.PostJson($"webhooks/deliveries/{delivery}/redeliver")).Expect(HttpStatusCode.OK);
        var withheld = await SentAsync(host, receiver);
        Assert.Equal(root, (string?)withheld["entryId"]);
        Assert.Null(withheld["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)withheld["documentReason"]);
        Assert.Null(withheld["payload"]);
        Assert.Empty(withheld["cacheTags"]!.AsArray());
        Assert.Equal("[[\"members\"]]", withheld["visibility"]!.ToJsonString());

        // What is stored is what dispatch made.
        var stored = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]![0]!["payload"]!["data"]!;
        Assert.Equal(2, stored["document"]!["body"]!["fields"]!["tags"]!.AsArray().Count);

        static async Task<string> TagAsync(AroniaTestHost host, string label) =>
            await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } });
    }

    [Fact]
    public async Task A_send_whose_select_no_longer_fits_the_model_goes_without_its_document_and_the_webhook_says_why()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var receiver = await FakeReceiver.StartAsync();
        await using var first = await AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var webhook = await WebhookAsync(first.Authoring, "article", "heading,summary", receiver.Url());
        first.Clock.Advance(TimeSpan.FromSeconds(1));
        var author = await Entries.CreateAndPublishAsync(first, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(first, Entries.Article("root", "Root", author, extra: new JsonObject { ["summary"] = "Short" }));
        await BodiesAsync(first, first.Authoring, webhook, 1);
        receiver.Status = 500;
        Assert.Equal("Short", (string?)(await SentAsync(first, receiver))["document"]!["body"]!["fields"]!["summary"]);
        Assert.Null((await first.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json["documentWarning"]);

        await using var host = await Versioned.StartAsync(first, "sha256:pruned", manifest => Fields(manifest, "article").Remove(Field(manifest, "article", "summary")));
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        var retried = await SentAsync(host, receiver);
        Assert.Null(retried["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)retried["documentReason"]);
        Assert.Contains("no longer fits the model", (string?)(await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json["documentWarning"], StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_public_webhook_leaves_out_of_a_document_keeps_its_shape()
    {
        var (hidden, shown) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        var body = Json($$"""
            {
              "id": "{{shown}}", "type": "landingPage", "sys": { "title": "Home" },
              "fields": {
                "sys": 5, "kind": "internal", "ref": 7, "attrs": "plain",
                "author": { "id": "{{hidden}}", "type": "author", "sys": { "title": "Kari", "url": null } },
                "cta": { "kind": "internal", "ref": { "id": "{{hidden}}", "type": "article", "sys": { "title": "Inside" } }, "url": "/inside" },
                "sections": [ { "key": "s1", "type": "hero", "sys": { "ref": "{{hidden}}" }, "fields": {} }, { "key": "s2", "type": "hero", "sys": { "ref": null }, "fields": {} } ],
                "content": { "type": "doc", "content": [
                  { "type": "component", "attrs": { "componentType": "hero", "ref": "{{hidden}}", "sys": { "ref": "{{hidden}}" }, "fields": { "headline": "Shared" } } },
                  { "type": "paragraph", "content": [ { "type": "text", "text": "Read more", "marks": [
                    { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{hidden}}", "type": "article", "sys": { "title": "Inside", "url": "/inside", "locale": "en" } }, "anchor": "part", "query": "tab=one", "url": "/inside?tab=one#part" } } ] } ] } ] }
              }
            }
            """);
        var found = new HashSet<Guid>();
        WebhookDocumentReader.Entries(body, found);
        Assert.Equal(new[] { hidden, shown }.Order(), found.Select(g => g.ToString()).Order());

        Assert.False(WebhookDocumentReader.LeaveOut(body, id => id.ToString() == hidden));
        var fields = body["fields"]!;
        Assert.Equal(5, (int)fields["sys"]!);
        Assert.Null(fields["author"]);
        Assert.Null(fields["cta"]);
        Assert.Equal(["s2"], fields["sections"]!.AsArray().Select(s => (string?)s!["key"]));
        var content = fields["content"]!["content"]!.AsArray();
        Assert.Equal("paragraph", (string?)Assert.Single(content)!["type"]);
        var mark = content[0]!["content"]![0]!["marks"]![0]!;
        Assert.Equal("link", (string?)mark["type"]);
        var attrs = mark["attrs"]!;
        var link = attrs["ref"]!;
        Assert.Equal(hidden, (string?)link["id"]);
        Assert.Equal("""{"title":null,"url":null,"locale":null}""", link["sys"]!.ToJsonString());
        Assert.Null(attrs["url"]);
        Assert.Equal("part", (string?)attrs["anchor"]);
        Assert.Equal("tab=one", (string?)attrs["query"]);
    }

    [Fact]
    public async Task Each_attempt_of_a_public_webhook_goes_by_the_fields_visibility_at_that_time()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var receiver = await FakeReceiver.StartAsync();
        await using var first = await AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var webhook = await PublicWebhookAsync(first.Authoring, receiver.Url());
        first.Clock.Advance(TimeSpan.FromSeconds(1));
        var author = await Entries.CreateAndPublishAsync(first, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(first, Entries.Article("root", "Root", author, extra: new JsonObject { ["summary"] = "For everyone, once" }));
        await BodiesAsync(first, first.Authoring, webhook, 1);
        receiver.Status = 500;
        Assert.Equal("For everyone, once", (string?)(await SentAsync(first, receiver))["document"]!["body"]!["fields"]!["summary"]);

        // A host whose model gives the field (and the author's name) a visibility that leaves the public out.
        await using var host = await Versioned.StartAsync(first, "sha256:visible", manifest =>
        {
            Field(manifest, "article", "summary")["visibility"] = new JsonArray("members");
            Field(manifest, "author", "name")["visibility"] = new JsonArray("members");
        });
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        var retried = (JsonObject)(await SentAsync(host, receiver))["document"]!["body"]!["fields"]!;
        Assert.Equal("Root", (string?)retried["heading"]);
        Assert.False(retried.ContainsKey("summary"));
        Assert.False(retried["author"]!["fields"]!.AsObject().ContainsKey("name"));
        Assert.DoesNotContain("Kari", retried.ToJsonString(), StringComparison.Ordinal);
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
        Assert.False(body["fields"]!.AsObject().ContainsKey("emailLine"));
        Assert.Equal(["email", "emailLine"], body["withheld"]!.AsArray().Select(k => (string?)k));
    }
}
