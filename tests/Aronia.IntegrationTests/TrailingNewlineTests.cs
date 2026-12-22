using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A name or an id with a newline after it is another name, and is refused as one (#362): .NET's <c>$</c> also matches before a
/// final newline.
/// </summary>
public sealed class TrailingNewlineTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static JsonObject Webhook(string name, string url, string header, string filter = "entry.published") => new()
    {
        ["name"] = name,
        ["url"] = url,
        ["events"] = new JsonArray(filter),
        ["headers"] = new JsonObject { [header] = "secret" },
    };

    [Fact]
    public async Task A_webhook_header_name_or_event_filter_with_a_final_newline_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var refused = (await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "X-Key\n"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/headers", (string?)refused["errors"]![0]!["pointer"]);
        refused = (await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "X-Key", "entry.published\n"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/events", (string?)refused["errors"]![0]!["pointer"]);

        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "X-Key"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = new JsonObject { ["X-Key\n"] = "secret" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        Assert.Equal("secret", Assert.Single(receiver.Requests).Headers["x-key"]);
    }

    /// <summary>One stored before the rule held keeps working: it is listed, delivers what it can, and any other setting can change.</summary>
    [Fact]
    public async Task A_stored_webhook_with_such_a_header_still_loads_and_can_be_changed()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("old", receiver.Url(), "X-Key"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        await Database.ExecuteAsync(host, """UPDATE aronia.webhooks SET headers = '{"X-Key\n": "secret", "X-Other": "kept"}'""");

        Assert.Contains("X-Key\n", Names((await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!));
        Assert.Contains("X-Key\n", Names((await host.Authoring.GetJson($"webhooks/{id}")).Expect(HttpStatusCode.OK).Json));
        var changed = (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["url"] = receiver.Url("new") })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("X-Key\n", Names(changed));
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["enabled"] = false })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["enabled"] = true })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        var sent = Assert.Single(receiver.Requests);
        Assert.Equal(("/new", "kept", false), (sent.Path, sent.Headers["x-other"], sent.Headers.ContainsKey("x-key")));

        changed = (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = new JsonObject { ["X-Key"] = "secret" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["X-Key"], Names(changed));
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        Assert.Equal("secret", receiver.Requests.Last().Headers["x-key"]);
    }

    [Fact]
    public async Task An_entry_reference_with_a_final_newline_is_refused()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        foreach (var reference in new[] { $"{author}\n", $"{author}:nb\n" })
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = reference }))
                .Problem(HttpStatusCode.BadRequest, "usage", "badRef");
            (await host.Authoring.GetJson("entries/" + Uri.EscapeDataString(reference))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = author })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_batch_name_with_a_final_newline_is_refused()
    {
        await using var host = await StartAsync();
        JsonObject Batch(string name) => new() { [name] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "author" } } };
        (await host.Query.PostJson("batch", Batch("a"))).Expect(HttpStatusCode.OK);
        (await host.Query.PostJson("batch", Batch("a\n"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    /// <summary>A slug is part of a path, a pattern says what a whole value may be, and an item key is part of a patch path.</summary>
    [Fact]
    public async Task A_slug_a_patterned_text_or_an_item_key_with_a_final_newline_is_refused()
    {
        await using var host = await StartAsync();
        // A draft takes both; publishing refuses them. The slug would be the page's path, and the label breaks its [Pattern], "^[A-Za-zÆØÅæøå ]+$".
        foreach (var (type, entry) in new[]
        {
            ("page", Entries.LandingPage("spring\n", site: "main")),
            ("tag", new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Spring\n" } }),
        })
        {
            var id = await Entries.CreateAsync(host, entry);
            var refused = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.UnprocessableEntity).Json;
            Assert.Equal((type, "fieldInvalid"), (type, (string?)refused["reason"]));
            if (type == "tag")
            {
                Assert.Contains("]+$ (it ends with a line break)", (string?)refused["errors"]![0]!["message"], StringComparison.Ordinal);
            }
        }
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        JsonObject Article(string key) => Entries.Article("summer", "Summer", author, extra: new()
        {
            ["sections"] = new JsonArray(new JsonObject { ["key"] = key, ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Hello" } }),
        });
        (await host.Authoring.PostJson("entries", Article("a\n"))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        await Entries.CreateAsync(host, Article("a"));
    }

    private static string[] Names(JsonNode webhook) => [.. webhook["headers"]!.AsArray().Select(h => (string)h!)];
}
