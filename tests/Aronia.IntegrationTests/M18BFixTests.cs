using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>The fixes from M18-B's verification (documents in webhook deliveries).</summary>
public sealed class M18BFixTests
{
    private static readonly Dictionary<string, string?> Roles = new()
    {
        ["Aronia:Access:Roles:hooks:0"] = "content.read",
        ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
        ["Aronia:Access:Roles:hooks:2"] = "SeoPermission",
        ["Aronia:Access:Roles:plain:0"] = "content.read",
        ["Aronia:Access:Roles:plain:1"] = "webhooks.manage",
        ["Aronia:Access:Roles:blind:0"] = "webhooks.manage",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration ?? Roles);

    private static async Task<(HttpClient Client, string TokenId)> ServiceAsync(AroniaTestHost host, string role, params string[] scopes)
    {
        var created = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = role + Guid.NewGuid().ToString("N")[..6], ["roles"] = new JsonArray(role),
            ["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode?)s)]),
        })).Expect(HttpStatusCode.Created).Json;
        return (host.CreateAuthoringClient((string)created["secret"]!), (string)created["token"]!["id"]!);
    }

    private static async Task<string> WebhookAsync(HttpClient client, JsonObject body)
    {
        body["url"] ??= "http://127.0.0.1:9/hook";
        return (string)(await client.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    private static async Task<List<JsonObject>> ListAsync(HttpClient client, string webhook) =>
        [.. (await client.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(d => (JsonObject)d!).Reverse()];

    private static async Task<List<JsonObject>> DispatchAsync(AroniaTestHost host, string webhook, Func<List<JsonObject>, bool> done)
    {
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            var items = await ListAsync(host.Authoring, webhook);
            if (done(items))
            {
                return items;
            }
            Assert.True(DateTime.UtcNow < deadline, "the deliveries are dispatched");
            await Task.Delay(100, Ct);
        }
    }

    private static JsonObject Data(JsonObject delivery) => (JsonObject)delivery["payload"]!["data"]!;

    private static string? EntryOf(JsonObject delivery) => (string?)Data(delivery)["entryId"];

    /// <summary>Fix 1: the list shows stored documents only as the caller may read them.</summary>
    [Fact]
    public async Task The_deliveries_list_strips_fields_the_caller_may_not_see_and_documents_without_content_read()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (hooks, _) = await ServiceAsync(host, "hooks", "admin", "content:read");
        var (plain, _) = await ServiceAsync(host, "plain", "admin", "content:read");
        var (blind, _) = await ServiceAsync(host, "blind", "admin");
        using (hooks)
        using (plain)
        using (blind)
        {
            var webhook = await WebhookAsync(hooks, new JsonObject
            {
                ["name"] = "seo", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document", ["select"] = "heading,seo",
            });
            var article = await Entries.CreateAndPublishAsync(host, Entries.Article("seo", "Seo", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Secret" } }));
            await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == article));

            Assert.Equal("Secret", (string?)Data((await ListAsync(hooks, webhook)).Single(x => EntryOf(x) == article))["document"]!["body"]!["fields"]!["seo"]!["title"]);
            var stripped = (JsonObject)Data((await ListAsync(plain, webhook)).Single(x => EntryOf(x) == article))["document"]!["body"]!["fields"]!;
            Assert.Equal("Seo", (string?)stripped["heading"]);
            Assert.False(stripped.ContainsKey("seo"));
            var none = Data((await ListAsync(blind, webhook)).Single(x => EntryOf(x) == article));
            Assert.Null(none["document"]);
            Assert.Equal(WebhookDocuments.Withheld, (string?)none["documentReason"]);
        }
    }

    /// <summary>Fix 1: a new reader never sends documents read with the previous reader's rights.</summary>
    [Fact]
    public async Task Saving_the_settings_as_another_reader_withholds_queued_documents_and_redelivery_does_too()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (hooks, _) = await ServiceAsync(host, "hooks", "admin", "content:read");
        var (plain, _) = await ServiceAsync(host, "plain", "admin", "content:read");
        using (hooks)
        using (plain)
        {
            var webhook = await WebhookAsync(hooks, new JsonObject
            {
                ["name"] = "seo", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document", ["select"] = "heading,seo",
            });
            var first = await Entries.CreateAndPublishAsync(host, Entries.Article("first", "First", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Secret" } }));
            var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Secret" } }));
            var items = await DispatchAsync(host, webhook, d => d.Count(x => EntryOf(x) == first || EntryOf(x) == second) == 2);
            var dead = (string)items.Single(x => EntryOf(x) == first)["id"]!;
            await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET state = 'dead' WHERE id = $1::uuid", dead);

            // The same reader saving again changes nothing it queued.
            (await hooks.PatchJson($"webhooks/{webhook}", new JsonObject { ["select"] = "heading,seo" })).Expect(HttpStatusCode.OK);
            Assert.NotNull(Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == second))["document"]);

            // Another reader moves the URL: the queued delivery goes without its document; the dead one stays as it went.
            (await plain.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = "http://127.0.0.1:9/elsewhere" })).Expect(HttpStatusCode.OK);
            items = await ListAsync(host.Authoring, webhook);
            var queued = Data(items.Single(x => EntryOf(x) == second));
            Assert.Null(queued["document"]);
            Assert.Equal(WebhookDocuments.Withheld, (string?)queued["documentReason"]);
            Assert.NotNull(Data(items.Single(x => EntryOf(x) == first))["document"]);

            // Sending the dead one again goes to the new URL, so without the document the old reader read.
            var again = (await plain.PostJson($"webhooks/deliveries/{dead}/redeliver")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("pending", (string?)again["state"]);
            var redelivered = Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == first));
            Assert.Null(redelivered["document"]);
            Assert.Equal(WebhookDocuments.Withheld, (string?)redelivered["documentReason"]);
        }
    }

    /// <summary>Fix 2: a webhook's reader keeps its revoked OAuth token's row, so the recheck still refuses it.</summary>
    [Fact]
    public async Task Retention_keeps_a_revoked_oauth_token_a_webhooks_reader_names()
    {
        await using var host = await StartAsync();
        var (hooks, tokenId) = await ServiceAsync(host, "hooks", "admin", "content:read");
        using (hooks)
        {
            var webhook = await WebhookAsync(hooks, new JsonObject { ["name"] = "kept", ["events"] = new JsonArray("entry.published"), ["include"] = "document" });
            await Database.ExecuteAsync(host, "UPDATE aronia.api_tokens SET kind = 'oauth', revoked_at = '2000-01-01', expires_at = '2000-01-01' WHERE id = $1::uuid", tokenId);
            host.Clock.Advance(TimeSpan.FromDays(2));
            await RetentionAsync(host);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE id = $1::uuid", Guid.Parse(tokenId)));

            // Once nothing names it, it goes.
            (await host.Authoring.PostJson($"webhooks/{webhook}/delete")).Expect(HttpStatusCode.OK);
            await RetentionAsync(host);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE id = $1::uuid", Guid.Parse(tokenId)));
        }
    }

    private static async Task RetentionAsync(AroniaTestHost host)
    {
        (await host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
    }

    /// <summary>Fix 3: events about an entry whose row is gone still go out, with ids only.</summary>
    [Fact]
    public async Task Events_of_an_entry_abandoned_before_dispatch_go_out_with_ids_only()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await WebhookAsync(host.Authoring, new JsonObject
        {
            ["name"] = "drafts", ["events"] = new JsonArray("entry.*"), ["types"] = new JsonArray("article"), ["locales"] = new JsonArray("en"), ["include"] = "document",
        });
        var other = await WebhookAsync(host.Authoring, new JsonObject
        {
            ["name"] = "landing", ["events"] = new JsonArray("entry.*"), ["types"] = new JsonArray("landingPage"), ["include"] = "document",
        });
        var cs = await Cs.CreateAsync(host);
        var body = Entries.Article("short-lived", "Short", author, parent: root);
        body["changeset"] = cs;
        var entry = await Entries.CreateAsync(host, body);
        (await host.Authoring.PostConfirmed($"changesets/{cs}/abandon")).Expect(HttpStatusCode.OK);
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Article("marker", "Marker", author, parent: root));

        var items = await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == marker));
        var gone = items.Where(x => EntryOf(x) == entry).ToList();
        Assert.NotEmpty(gone);
        Assert.All(gone, x => Assert.Null(Data(x)["document"]));
        Assert.All(gone, x => Assert.Equal("en", (string?)Data(x)["locale"]));
        Assert.All(gone, x => Assert.Equal(WebhookDocuments.Gone, (string?)Data(x)["documentReason"]));
        // Its draft saves (whose payload names no type) are known by the type its creation named in the batch.
        Assert.Equal(["entry.created", "entry.draftSaved", "entry.draftSaved"], gone.Select(x => (string?)x["type"]).Order().ToList());
        // The type filter still applies to an entry that is gone.
        Assert.DoesNotContain(await ListAsync(host.Authoring, other), x => EntryOf(x) == entry);
    }

    /// <summary>Fix 5: where and select need include; a PATCH that sends them without it is refused, not dropped.</summary>
    [Fact]
    public async Task Where_or_select_on_a_webhook_without_include_is_refused()
    {
        await using var host = await StartAsync();
        var webhook = await WebhookAsync(host.Authoring, new JsonObject { ["name"] = "ids", ["events"] = new JsonArray("entry.published") });
        var where = (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["where"] = new JsonObject { ["type"] = new JsonObject { ["eq"] = "article" } } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/where", (string?)where["errors"]![0]!["pointer"]);
        var select = (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["select"] = "heading" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/select", (string?)select["errors"]![0]!["pointer"]);
        // Removing them is no change, and fine.
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["where"] = new JsonObject(), ["select"] = "" })).Expect(HttpStatusCode.OK);
    }

    /// <summary>Nit: a configured webhook carrying documents on events that aren't about entries stops the host.</summary>
    [Fact]
    public async Task A_configured_webhook_with_include_on_a_non_entry_pattern_is_refused_at_startup() =>
        await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:Endpoints:feed:Url"] = "http://127.0.0.1:9/feed",
            ["Aronia:Webhooks:Endpoints:feed:Secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Aronia:Webhooks:Endpoints:feed:Events:0"] = "changeset.*",
            ["Aronia:Webhooks:Endpoints:feed:Include"] = "document",
        }));

    /// <summary>Nit: a batch processed twice (a crash before its acknowledgement) adds no delivery twice.</summary>
    [Fact]
    public async Task A_batch_dispatched_twice_adds_each_locales_message_once()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await WebhookAsync(host.Authoring, new JsonObject { ["name"] = "all", ["events"] = new JsonArray("entry.published"), ["include"] = "document" });
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        var items = await DispatchAsync(host, webhook, d => d.Count(x => EntryOf(x) == article) == 2);

        // Rewind the cursor: the dispatcher reads the same events again.
        await Database.ExecuteAsync(host, "UPDATE aronia.consumers SET \"position\" = 0, tx_id = '0' WHERE name = $1", WebhookDispatcher.Consumer);
        await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
        var again = await ListAsync(host.Authoring, webhook);
        Assert.Equal(items.Select(x => (string?)x["messageId"]).Order(), again.Select(x => (string?)x["messageId"]).Order());
    }
}
