using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// A document in a delivery goes by its reader's site limit as a read does (docs/spec/10-platform.md#documents-in-deliveries-m18-b):
/// at dispatch, at each attempt to send, and for whoever lists the deliveries.
/// </summary>
public sealed class WebhookSiteLimitTests
{
    private const string Mona = "mona@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?> { ["Aronia:Access:Roles:hooks:0"] = "webhooks.manage" });

    private static JsonArray Grants(string? site) =>
        [new JsonObject { ["role"] = "hooks" }, site is null ? new JsonObject { ["role"] = "viewer" } : new JsonObject { ["role"] = "viewer", ["site"] = site }];

    private static async Task<HttpClient> MonaAsync(AroniaTestHost host, string? site)
    {
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Mona, ["grants"] = Grants(site) })).Expect(HttpStatusCode.Created);
        var access = host.Services.GetRequiredService<AccessOptions>();
        var token = await host.Executor.ExecuteAsync(new CreateToken { Name = "Mona's laptop", Scopes = ["admin", "content:read"] },
            new ExecutionOptions(Actor.ForUser(Mona, access, ["*"]).WithGrants([new GrantedRole("viewer", new GrantLimits()), new GrantedRole("hooks", new GrantLimits())], access)), Ct);
        return host.CreateAuthoringClient(token.Secret!);
    }

    private static Task<string> WebhookAsync(HttpClient client, string url, params string[] types) => WebhookAsync(client, url, null, types);

    private static async Task<string> WebhookAsync(HttpClient client, string url, JsonObject? where, params string[] types)
    {
        var body = new JsonObject
        {
            ["name"] = "Search index of " + string.Join(", ", types), ["url"] = url, ["include"] = "document", ["events"] = new JsonArray("entry.published"),
            ["types"] = new JsonArray([.. types.Select(t => (JsonNode)t)]), ["locales"] = new JsonArray("en"), ["sites"] = new JsonArray("docs"),
        };
        if (where is not null)
        {
            body["where"] = where;
        }
        return (string)(await client.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    /// <summary>An article of the docs site, and a shared hero that links to it.</summary>
    private static async Task<(string Article, string Hero)> ContentAsync(AroniaTestHost host)
    {
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (_, article) = await Entries.DocsRootAsync(host);
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Shared hero", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = article } },
        });
        return (article, hero);
    }

    /// <summary>The data of the deliveries about the article and the hero, as this client is shown them.</summary>
    private static async Task<(JsonObject Article, JsonObject Hero)> ShownAsync(AroniaTestHost host, HttpClient client, string webhook, (string Article, string Hero) of)
    {
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            var data = (await client.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!["payload"]!["data"]!).ToList();
            if (data.FirstOrDefault(d => (string?)d["entryId"] == of.Article) is { } article && data.FirstOrDefault(d => (string?)d["entryId"] == of.Hero) is { } hero)
            {
                return (article, hero);
            }
            Assert.True(DateTime.UtcNow < deadline, "the deliveries are dispatched");
            await Task.Delay(100, Ct);
        }
    }

    private static void AssertWithheld(JsonObject data)
    {
        Assert.Null(data["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)data["documentReason"]);
    }

    private static JsonObject Fields(JsonObject data) => (JsonObject)data["document"]!["body"]!["fields"]!;

    [Fact]
    public async Task A_webhook_whose_reader_reads_one_site_carries_nothing_of_another()
    {
        await using var host = await StartAsync();
        using var mona = await MonaAsync(host, "main");
        var webhook = await WebhookAsync(mona, "http://127.0.0.1:9/hook", "article", "hero");
        var filtered = await WebhookAsync(mona, "http://127.0.0.1:9/hook", new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2999-01-01" } }, "article");
        var of = await ContentAsync(host);
        var (article, hero) = await ShownAsync(host, host.Authoring, webhook, of);
        AssertWithheld(article);
        Assert.Equal("Shared hero", (string?)Fields(hero)["headline"]);
        Assert.Null(Fields(hero)["callToAction"]);
        Assert.DoesNotContain(of.Article, hero["document"]!.ToJsonString(), StringComparison.Ordinal);

        // An event isn't left out for what its document says to a reader who may not read it: a where would tell.
        var withWhere = (await host.Authoring.GetJson($"webhooks/{filtered}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        AssertWithheld((JsonObject)Assert.Single(withWhere, d => (string?)d!["payload"]!["data"]!["entryId"] == of.Article)!["payload"]!["data"]!);
    }

    [Fact]
    public async Task Each_attempt_to_send_and_whoever_lists_go_by_the_site_limit_as_it_is_then()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        using var mona = await MonaAsync(host, null);
        var webhook = await WebhookAsync(mona, receiver.Url(), "article", "hero");
        var of = await ContentAsync(host);
        var (article, hero) = await ShownAsync(host, mona, webhook, of);
        Assert.NotNull(article["document"]);
        Assert.NotNull(Fields(hero)["callToAction"]);

        (await host.Authoring.PutJson($"users/{Mona}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = Grants("main") })).Expect(HttpStatusCode.OK);
        (article, hero) = await ShownAsync(host, mona, webhook, of);
        AssertWithheld(article);
        Assert.Null(Fields(hero)["callToAction"]);
        // Someone who reads every site is shown what was stored.
        Assert.NotNull((await ShownAsync(host, host.Authoring, webhook, of)).Article["document"]);

        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        var sent = receiver.Requests.Select(r => (JsonObject)JsonNode.Parse(r.Body)!["data"]!).ToList();
        AssertWithheld(sent.First(d => (string?)d["entryId"] == of.Article));
        var sentHero = sent.First(d => (string?)d["entryId"] == of.Hero);
        Assert.Equal("Shared hero", (string?)Fields(sentHero)["headline"]);
        Assert.Null(Fields(sentHero)["callToAction"]);
    }
}
