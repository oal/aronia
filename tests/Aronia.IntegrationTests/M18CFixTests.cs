using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>The fixes from M18-C's verification (the readers of webhook documents, and step-up for minting tokens from a session).</summary>
public sealed class M18CFixTests
{
    private static readonly Dictionary<string, string?> Roles = new()
    {
        ["Aronia:Access:Roles:hooks:0"] = "content.read",
        ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
        ["Aronia:Access:Roles:hooks:2"] = "SeoPermission",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration ?? Roles);

    private static async Task<HttpClient> ServiceAsync(AroniaTestHost host, string role, params string[] scopes)
    {
        var created = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = role + Guid.NewGuid().ToString("N")[..6], ["roles"] = new JsonArray(role),
            ["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode?)s)]),
        })).Expect(HttpStatusCode.Created).Json;
        return host.CreateAuthoringClient((string)created["secret"]!);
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

    private static JsonObject Sent(FakeReceiver receiver, string entry) =>
        (JsonObject)receiver.Requests.Select(r => JsonNode.Parse(r.Body)!["data"]!).Single(d => (string?)d["entryId"] == entry)!;

    /// <summary>
    /// Fix 1: the dispatcher reads the webhook (and its reader) before it reads documents and inserts deliveries, so a
    /// settings save in between leaves a delivery tagged with the previous reader that the save's withholding never saw.
    /// The sender withholds it when it sends. The race is played step by step: the delivery is out of the save's reach
    /// (dead) while the save runs, and queued after it, as the dispatcher's late insert would be.
    /// </summary>
    [Fact]
    public async Task A_delivery_read_with_the_previous_readers_rights_goes_without_its_document_when_sent()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var hooks = await ServiceAsync(host, "hooks", "admin", "content:read");
        using var other = await ServiceAsync(host, "hooks", "admin", "content:read");
        var webhook = (string)(await hooks.PostJson("webhooks", new JsonObject
        {
            ["name"] = "seo", ["url"] = receiver.Url("old"), ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"),
            ["include"] = "document", ["select"] = "heading,seo",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("seo", "Seo", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Secret" } }));
        var delivery = (string)(await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == article))).Single(x => EntryOf(x) == article)["id"]!;
        Assert.NotNull(Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == article))["document"]);

        await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET state = 'dead' WHERE id = $1::uuid", delivery);
        (await other.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = receiver.Url("new") })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET state = 'pending' WHERE id = $1::uuid", delivery);

        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        var sent = Sent(receiver, article);
        Assert.Equal("/new", receiver.Requests.Single().Path);
        Assert.Null(sent["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)sent["documentReason"]);
        var stored = Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == article));
        Assert.Null(stored["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)stored["documentReason"]);
    }

    /// <summary>Fix 2: a configured webhook reads as the system, so sending one of its deliveries again keeps the document.</summary>
    [Fact]
    public async Task Redelivering_a_configured_webhooks_delivery_keeps_its_document()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:Endpoints:feed:Url"] = "http://127.0.0.1:9/feed",
            ["Aronia:Webhooks:Endpoints:feed:Secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Aronia:Webhooks:Endpoints:feed:Events:0"] = "entry.published",
            ["Aronia:Webhooks:Endpoints:feed:Types:0"] = "article",
            ["Aronia:Webhooks:Endpoints:feed:Include"] = "document",
        });
        var webhook = (string)(await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("feed", "Feed", author, parent: root));
        var delivery = (string)(await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == article))).Single(x => EntryOf(x) == article)["id"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET state = 'dead' WHERE id = $1::uuid", delivery);

        (await host.Authoring.PostJson($"webhooks/deliveries/{delivery}/redeliver")).Expect(HttpStatusCode.OK);
        var again = Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == article));
        Assert.Equal("Feed", (string?)again["document"]!["body"]!["fields"]!["heading"]);
        Assert.Null(again["documentReason"]);
    }

    /// <summary>Nit: a document stored before readers were recorded (reader null) counts as another reader's.</summary>
    [Fact]
    public async Task A_document_without_a_recorded_reader_is_withheld_by_a_save_and_by_the_sender()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var hooks = await ServiceAsync(host, "hooks", "admin", "content:read");
        var webhook = (string)(await hooks.PostJson("webhooks", new JsonObject
        {
            ["name"] = "seo", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var first = await Entries.CreateAndPublishAsync(host, Entries.Article("first", "First", author, parent: root));
        await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == first));
        await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET reader = NULL WHERE webhook_id = $1::uuid", webhook);

        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        Assert.Null(Sent(receiver, first)["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)Sent(receiver, first)["documentReason"]);

        // A queued one is withheld when the same reader saves the settings again, too.
        var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root));
        await DispatchAsync(host, webhook, d => d.Any(x => EntryOf(x) == second));
        await Database.ExecuteAsync(host, "UPDATE aronia.webhook_deliveries SET reader = NULL WHERE webhook_id = $1::uuid", webhook);
        (await hooks.PatchJson($"webhooks/{webhook}", new JsonObject { ["select"] = "heading" })).Expect(HttpStatusCode.OK);
        Assert.Equal(WebhookDocuments.Withheld, (string?)Data((await ListAsync(host.Authoring, webhook)).Single(x => EntryOf(x) == second))["documentReason"]);
    }

    private static async Task<Guid> SessionAsync(AroniaTestHost host, bool steppedUp)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, $"""
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, {(steppedUp ? "$3, 'passkey'" : "NULL, NULL")})
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return session;
    }

    /// <summary>
    /// Fix 3: a token (or a service client's secret) minted from a session acts without one, which a destructive job run
    /// doesn't ask to step up; so minting it from a session needs the step-up. Tokens without a session (the CLI's, a
    /// service's) mint as before.
    /// </summary>
    [Fact]
    public async Task Creating_a_token_from_a_session_needs_a_step_up()
    {
        await using var host = await StartAsync();
        foreach (var create in new[] { new CreateToken { Name = "script" }, new CreateToken { Name = "service", Kind = "service", Scopes = ["content:read"] } })
        {
            var plain = await SessionAsync(host, steppedUp: false);
            var refused = await Assert.ThrowsAsync<ProblemException>(async () =>
                await host.Executor.ExecuteAsync(create, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = plain }), Ct));
            Assert.Equal("stepUpRequired", refused.Problem.Reason);
            Assert.Equal("/auth/step-up?return=" + Uri.EscapeDataString("/admin/settings/connections"), (string?)refused.Problem.Extensions?["stepUp"]);

            var stepped = await SessionAsync(host, steppedUp: true);
            var created = await host.Executor.ExecuteAsync(create, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = stepped }), Ct);
            Assert.NotEmpty(created.Secret!);
        }

        // A service client's secret is such a credential too: registering one, or giving it a new secret.
        var session = await SessionAsync(host, steppedUp: false);
        var asSession = new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = session });
        var register = new CreateClient { Name = "deploy", Roles = ["hooks"] };
        Assert.Equal("stepUpRequired", (await Assert.ThrowsAsync<ProblemException>(async () => await host.Executor.ExecuteAsync(register, asSession, Ct))).Problem.Reason);
        var client = await host.Executor.ExecuteAsync(register, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = await SessionAsync(host, steppedUp: true) }), Ct);
        Assert.Equal("stepUpRequired", (await Assert.ThrowsAsync<ProblemException>(async () =>
            await host.Executor.ExecuteAsync(new RotateClientSecret { Client = client.Client.Id }, asSession, Ct))).Problem.Reason);

        // Without a session nothing changes.
        (await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "script" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"clients/{client.Client.Id}/rotate-secret")).Expect(HttpStatusCode.OK);
    }
}
