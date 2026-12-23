using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Operations.Access;
using Aronia.Query;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>M18-B: documents in webhook deliveries (docs/spec/10-platform.md#documents-in-deliveries-m18-b).</summary>
public sealed class WebhookDocumentTests
{
    private static readonly Dictionary<string, string?> HookRole = new()
    {
        ["Aronia:Access:Roles:hooks:0"] = "content.read",
        ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
        ["Aronia:Access:Roles:hooks:2"] = "SeoPermission",
    };

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> WebhookAsync(AroniaTestHost host, JsonObject body, HttpClient? client = null)
    {
        body["url"] ??= "http://127.0.0.1:9/hook";
        return (string)(await (client ?? host.Authoring).PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    /// <summary>Dispatches until <paramref name="done"/> holds for the webhook's deliveries (oldest first), and returns them.</summary>
    private static async Task<List<JsonObject>> DeliveriesAsync(AroniaTestHost host, string webhook, Func<List<JsonObject>, bool> done)
    {
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            var items = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!).Reverse().ToList();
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

    [Fact]
    public async Task Done_when_a_changesets_draft_a_published_documents_where_and_select_and_a_creator_losing_a_field_permission()
    {
        await using var host = await StartAsync(HookRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var service = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Hooks", ["roles"] = new JsonArray("hooks"), ["scopes"] = new JsonArray("admin", "content:read"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var hooks = host.CreateAuthoringClient(service);

        // A webhook on entry.draftSaved in a changeset gets that changeset's draft.
        var drafts = await WebhookAsync(host, new JsonObject
        {
            ["name"] = "drafts", ["events"] = new JsonArray("entry.draftSaved"), ["types"] = new JsonArray("article"), ["include"] = "document", ["select"] = "heading",
        }, hooks);
        // One on entry.published with a where gets only matching entries, with a selected body.
        var published = await WebhookAsync(host, new JsonObject
        {
            ["name"] = "published", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document",
            ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } }, ["select"] = "heading,seo,seoLine",
        }, hooks);
        var view = (await host.Authoring.GetJson($"webhooks/{published}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("document", (string?)view["include"]);
        Assert.Equal("heading,seo,seoLine", (string?)view["select"]);
        Assert.Equal("service", (string?)view["reader"]!["kind"]);

        var old = await Entries.CreateAndPublishAsync(host, Entries.Article("old", "Old", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2026-01-01" }));
        var fresh = await Entries.CreateAsync(host, Entries.Article("fresh", "Fresh", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Search title" } }));
        (await host.Authoring.PostJson($"entries/{fresh}/publish")).Expect(HttpStatusCode.OK);
        var items = await DeliveriesAsync(host, published, d => d.Any(x => EntryOf(x) == fresh));
        var delivery = Assert.Single(items);
        Assert.Equal(fresh, EntryOf(delivery));
        var document = (JsonObject)Data(delivery)["document"]!;
        Assert.Equal("published", (string?)document["source"]);
        Assert.Null(document["layer"]);
        Assert.Equal("en", (string?)document["locale"]);
        Assert.NotNull((string?)document["version"]);
        Assert.Equal("Fresh", (string?)document["body"]!["fields"]!["heading"]);
        Assert.Equal("Search title", (string?)document["body"]!["fields"]!["seo"]!["title"]);
        Assert.Equal("SEO: Search title", (string?)document["body"]!["fields"]!["seoLine"]);
        Assert.Null(document["body"]!["fields"]!["summary"]);
        Assert.False(((JsonObject)document["body"]!["fields"]!).ContainsKey("summary"));
        Assert.Equal($"msg_{Guid.Parse((string)Data(delivery)["id"]!):N}_en", (string?)delivery["messageId"]);
        Assert.NotEqual(old, EntryOf(delivery));

        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, fresh, cs, new JsonObject { ["heading"] = "In the campaign" }, "en")).Expect(HttpStatusCode.OK);
        var draft = (await DeliveriesAsync(host, drafts, d => d.Any(x => (string?)Data(x)["changesetId"] == cs))).Single(x => (string?)Data(x)["changesetId"] == cs);
        document = (JsonObject)Data(draft)["document"]!;
        Assert.Equal("draft", (string?)document["source"]);
        Assert.Equal(cs, (string?)document["layer"]);
        Assert.Equal("In the campaign", (string?)document["body"]!["fields"]!["heading"]);

        // The creator loses the field's permission: the field is no longer sent.
        await using var restarted = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Access:Roles:hooks:2"] = "content.read" });
        var again = await Entries.CreateAndPublishAsync(restarted, Entries.Article("again", "Again", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Hidden" } }));
        items = await DeliveriesAsync(restarted, published, d => d.Any(x => EntryOf(x) == again));
        var body = (JsonObject)Data(items.Single(x => EntryOf(x) == again))["document"]!["body"]!;
        Assert.Equal("Again", (string?)body["fields"]!["heading"]);
        Assert.False(((JsonObject)body["fields"]!).ContainsKey("seo"));
        Assert.False(((JsonObject)body["fields"]!).ContainsKey("seoLine"));
    }

    [Fact]
    public async Task One_delivery_per_locale_the_event_names_narrowed_by_the_webhooks_locales_and_the_shared_draft_is_a_layer()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var all = await WebhookAsync(host, new JsonObject { ["name"] = "all", ["events"] = new JsonArray("entry.published", "entry.draftSaved"), ["include"] = "document" });
        var nb = await WebhookAsync(host, new JsonObject { ["name"] = "nb", ["events"] = new JsonArray("entry.published"), ["locales"] = new JsonArray("nb"), ["include"] = "document" });
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var items = await DeliveriesAsync(host, all, d => d.Count(x => (string?)x["type"] == "entry.published" && EntryOf(x) == article) == 2);
        var publishes = items.Where(x => (string?)x["type"] == "entry.published" && EntryOf(x) == article).ToList();
        Assert.Equal(["en", "nb"], publishes.Select(x => (string?)Data(x)["locale"]).Order().ToList());
        var eventId = Guid.Parse((string)Data(publishes[0])["id"]!);
        Assert.All(publishes, x => Assert.Equal($"msg_{eventId:N}_{Data(x)["locale"]}", (string?)x["messageId"]));
        Assert.Equal("Hjem", (string?)publishes.Single(x => (string?)Data(x)["locale"] == "nb")["payload"]!["data"]!["document"]!["body"]!["fields"]!["heading"]);
        // The shared draft's saves carry the shared draft.
        var saved = items.Where(x => (string?)x["type"] == "entry.draftSaved" && EntryOf(x) == article && (string?)Data(x)["locale"] == "nb").ToList();
        Assert.NotEmpty(saved);
        Assert.All(saved, x => Assert.Equal("shared", (string?)Data(x)["document"]?["layer"]));

        var narrowed = await DeliveriesAsync(host, nb, d => d.Any(x => EntryOf(x) == article));
        Assert.Equal(["nb"], narrowed.Where(x => EntryOf(x) == article).Select(x => (string?)Data(x)["locale"]).ToList());
    }

    [Fact]
    public async Task Documents_that_are_gone_and_none_events_go_out_with_ids_only_and_where_checks_the_last_published_document()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await WebhookAsync(host, new JsonObject
        {
            ["name"] = "lifecycle", ["events"] = new JsonArray("entry.published", "entry.unpublished", "entry.draftDiscarded"), ["types"] = new JsonArray("article"),
            ["include"] = "document", ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } },
        });
        var old = await Entries.CreateAndPublishAsync(host, Entries.Article("old", "Old", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2026-01-01" }));
        var gone = await Entries.CreateAndPublishAsync(host, Entries.Article("gone", "Gone", author, parent: root));
        // Unpublished and deleted before the dispatcher reads: no document to check the where against, so ids only.
        (await host.Authoring.PostJson($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{old}/unpublish")).Expect(HttpStatusCode.OK);
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Article("marker", "Marker", author, parent: root));
        var items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == marker));
        var publishedGone = items.Single(x => EntryOf(x) == gone && (string?)x["type"] == "entry.published");
        Assert.Null(Data(publishedGone)["document"]);
        Assert.Equal(WebhookDocuments.Gone, (string?)Data(publishedGone)["documentReason"]);
        var unpublished = items.Single(x => EntryOf(x) == gone && (string?)x["type"] == "entry.unpublished");
        Assert.Null(Data(unpublished)["document"]);
        Assert.False(Data(unpublished).ContainsKey("documentReason"));
        Assert.Equal("en", (string?)Data(unpublished)["locale"]);
        Assert.NotNull(Data(items.Single(x => EntryOf(x) == marker))["document"]);

        // A none event checks the where against the published document while there is one: a discarded draft of an
        // entry that doesn't match is not sent; one of an entry that matches goes out with ids only.
        var still = await Entries.CreateAndPublishAsync(host, Entries.Article("still", "Still", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2026-06-01" }));
        var matches = await Entries.CreateAndPublishAsync(host, Entries.Article("matches", "Matches", author, parent: root));
        foreach (var id in new[] { still, matches })
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostConfirmed($"entries/{id}/drafts/discard", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        }
        var last = await Entries.CreateAndPublishAsync(host, Entries.Article("last", "Last", author, parent: root));
        items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == last));
        Assert.DoesNotContain(items, x => EntryOf(x) == still);
        var discarded = items.Single(x => EntryOf(x) == matches && (string?)x["type"] == "entry.draftDiscarded");
        Assert.Null(Data(discarded)["document"]);
        Assert.False(Data(discarded).ContainsKey("documentReason"));
    }

    [Fact]
    public async Task A_reader_who_cant_act_any_more_sends_ids_only_with_a_reason_and_the_webhook_shows_a_warning()
    {
        await using var host = await StartAsync(HookRole);
        var created = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Hooks", ["roles"] = new JsonArray("hooks"), ["scopes"] = new JsonArray("admin", "content:read"),
        })).Expect(HttpStatusCode.Created).Json;
        using var hooks = host.CreateAuthoringClient((string)created["secret"]!);
        var webhook = await WebhookAsync(host, new JsonObject { ["name"] = "pages", ["events"] = new JsonArray("entry.published"), ["include"] = "document" }, hooks);
        var first = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main"));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == first));
        Assert.NotNull(Data(items.Single(x => EntryOf(x) == first))["document"]);

        (await host.Authoring.PostJson($"tokens/{created["token"]!["id"]}/revoke")).Expect(HttpStatusCode.OK);
        var second = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("second", site: "main", parent: first));
        items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == second));
        var withheld = Data(items.Single(x => EntryOf(x) == second));
        Assert.Null(withheld["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)withheld["documentReason"]);
        var view = (await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("can't act any more", (string?)view["documentWarning"], StringComparison.Ordinal);

        // Saving the webhook's settings again makes the one who saves it the reader, and the warning clears.
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["select"] = "heading" })).Expect(HttpStatusCode.OK);
        var third = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("third", site: "main", parent: first));
        items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == third));
        Assert.Equal("Hello", (string?)Data(items.Single(x => EntryOf(x) == third))["document"]!["body"]!["fields"]!["heading"]);
        view = (await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(view["documentWarning"]);
        Assert.Equal("user", (string?)view["reader"]!["kind"]);

        // A reader without content.read reads nothing either.
        await using var restarted = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Access:Roles:hooks:0"] = "webhooks.manage" });
        var service = (string)(await restarted.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Hooks 2", ["roles"] = new JsonArray("hooks"), ["scopes"] = new JsonArray("admin"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var blind = restarted.CreateAuthoringClient(service);
        var other = await WebhookAsync(restarted, new JsonObject { ["name"] = "blind", ["events"] = new JsonArray("entry.published"), ["include"] = "document" }, blind);
        var fourth = await Entries.CreateAndPublishAsync(restarted, Entries.LandingPage("fourth", site: "main", parent: first));
        items = await DeliveriesAsync(restarted, other, d => d.Any(x => EntryOf(x) == fourth));
        Assert.Equal(WebhookDocuments.Withheld, (string?)Data(items.Single(x => EntryOf(x) == fourth))["documentReason"]);
    }

    [Fact]
    public async Task Document_settings_are_checked_against_the_model_when_the_webhook_is_saved()
    {
        await using var host = await StartAsync();
        JsonObject Hook(JsonObject extra)
        {
            var body = new JsonObject { ["name"] = "hook-" + Guid.NewGuid().ToString("N")[..8], ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published") };
            foreach (var (key, value) in extra)
            {
                body[key] = value?.DeepClone();
            }
            return body;
        }
        async Task Refused(JsonObject extra, string reason) => (await host.Authoring.PostJson("webhooks", Hook(extra))).Problem(HttpStatusCode.BadRequest, "usage", reason);

        await Refused(new JsonObject { ["include"] = "body" }, "badInput");
        await Refused(new JsonObject { ["select"] = "heading" }, "badInput");
        await Refused(new JsonObject { ["include"] = "document", ["events"] = new JsonArray("changeset.*") }, "badInput");
        await Refused(new JsonObject { ["include"] = "document", ["events"] = new JsonArray("*") }, "badInput");
        await Refused(new JsonObject { ["include"] = "document", ["kind"] = "revalidate" }, "badInput");
        await Refused(new JsonObject { ["include"] = "document", ["types"] = new JsonArray("nope") }, "unknownType");
        await Refused(new JsonObject { ["include"] = "document", ["types"] = new JsonArray("article"), ["where"] = new JsonObject { ["heading"] = new JsonObject { ["eq"] = "x" } } }, "notFilterable");
        await Refused(new JsonObject { ["include"] = "document", ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["eq"] = "2027-01-01" } } }, "notFilterable");
        await Refused(new JsonObject { ["include"] = "document", ["types"] = new JsonArray("article"), ["where"] = new JsonObject { ["author"] = new JsonObject { ["id"] = 5 } } }, "badInput");
        await Refused(new JsonObject { ["include"] = "document", ["types"] = new JsonArray("article"), ["select"] = "nope" }, "badSelect");

        var ok = (string)(await host.Authoring.PostJson("webhooks", Hook(new JsonObject { ["include"] = "document", ["events"] = new JsonArray("entry.*"), ["types"] = new JsonArray("article") })))
            .Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        (await host.Authoring.PatchJson($"webhooks/{ok}", new JsonObject { ["select"] = "nope" })).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Authoring.PatchJson($"webhooks/{ok}", new JsonObject { ["events"] = new JsonArray("user.*") })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var cleared = (await host.Authoring.PatchJson($"webhooks/{ok}", new JsonObject { ["include"] = "none" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(cleared["include"]);
        Assert.Null(cleared["reader"]);

        // events.types describes every event type: its document source and labels.
        var types = (await host.Authoring.GetJson("events/types")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(EventTypes.All.Count, types.Count);
        var published = types.Single(t => (string?)t!["name"] == "entry.published")!;
        Assert.Equal("published", (string?)published["document"]);
        Assert.True((bool)published["entry"]!);
        Assert.Equal("Oppføring publisert", (string?)published["label"]!["nb"]);
        Assert.Equal("draft", (string?)types.Single(t => (string?)t!["name"] == "entry.draftSaved")!["document"]);
        Assert.Equal("none", (string?)types.Single(t => (string?)t!["name"] == "changeset.published")!["document"]);
    }

    [Fact]
    public async Task A_webhook_from_configuration_reads_as_the_system()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:Endpoints:feed:Url"] = "http://127.0.0.1:9/feed",
            ["Aronia:Webhooks:Endpoints:feed:Secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Aronia:Webhooks:Endpoints:feed:Events:0"] = "entry.published",
            ["Aronia:Webhooks:Endpoints:feed:Types:0"] = "article",
            ["Aronia:Webhooks:Endpoints:feed:Include"] = "document",
            ["Aronia:Webhooks:Endpoints:feed:Where"] = """{ "publishedOn": { "gte": "2027-01-01" } }""",
            ["Aronia:Webhooks:Endpoints:feed:Select"] = "heading,seo",
        });
        var webhook = (string)(await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var old = await Entries.CreateAndPublishAsync(host, Entries.Article("old", "Old", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2026-01-01" }));
        var fresh = await Entries.CreateAndPublishAsync(host, Entries.Article("fresh", "Fresh", author, parent: root, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "Search" } }));
        var items = await DeliveriesAsync(host, webhook, d => d.Any(x => EntryOf(x) == fresh));
        Assert.DoesNotContain(items, x => EntryOf(x) == old);
        Assert.Equal("Search", (string?)Data(items.Single(x => EntryOf(x) == fresh))["document"]!["body"]!["fields"]!["seo"]!["title"]);
        var view = (await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("config", (string?)view["source"]);
        Assert.Null(view["reader"]);

        // A where that doesn't fit the model stops the host at startup.
        await Assert.ThrowsAnyAsync<Exception>(() => host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Webhooks:Endpoints:feed:Where"] = """{ "heading": { "eq": "x" } }""" }));
    }

    [Fact]
    public void The_event_catalog_describes_every_event_type() =>
        Assert.Equal(EventTypes.All.Select(t => t.Name), EventCatalog.All.Select(t => t.Name));

    /// <summary>Records how many events each claim of the event log asks for.</summary>
    public class ClaimRecorder : DispatchProxy
    {
        private object _target = null!;
        private List<int> _claims = null!;

        public static T Over<T>(T target, List<int> claims) where T : class
        {
            var proxy = Create<T, ClaimRecorder>();
            ((ClaimRecorder)(object)proxy)._target = target;
            ((ClaimRecorder)(object)proxy)._claims = claims;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IEventLog.ClaimAsync))
            {
                _claims.Add((int)args![1]!);
            }
            var result = targetMethod.Invoke(_target, BindingFlags.DoNotWrapExceptions, null, args, null);
            return result is IEventLog log ? Over(log, _claims) : result;
        }
    }

    [Fact]
    public async Task A_document_that_is_too_large_leaves_the_others_and_their_order_and_the_batches_grow_back()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxExpandedSize"] = "35000" });
        // A bit over 10 000 for each time it is expanded: five don't fit.
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = new string('h', 5000) } });
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await WebhookAsync(host, new JsonObject { ["name"] = "pages", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document" });
        var pages = new List<string>();
        for (var i = 0; i < 41; i++)
        {
            pages.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Page {i}", author, parent: root,
                extra: i == 20 ? new JsonObject { ["sections"] = new JsonArray([.. Enumerable.Range(0, 5).Select(_ => (JsonNode)new JsonObject { ["type"] = "hero", ["ref"] = hero })]) } : null)));
        }

        // Every event in one run: other tests' transactions can hold the last ones back for a moment.
        var storage = host.Services.GetRequiredService<IStorage>();
        for (var deadline = DateTime.UtcNow.AddSeconds(30); ; await Task.Delay(50, Ct))
        {
            var cursor = EventCursor.Start;
            var last = Guid.Empty;
            while (await storage.EventLog.ReadAsync(cursor, 1000, Ct) is { Count: > 0 } more)
            {
                cursor = more[^1].Cursor;
                last = more.LastOrDefault(e => e.Event.Type == "entry.published")?.Event.EntryId ?? last;
            }
            if (last == Guid.Parse(pages[^1]))
            {
                break;
            }
            Assert.True(DateTime.UtcNow < deadline, "the events can be read");
        }
        var claims = new List<int>();
        await new WebhookDispatcher(ClaimRecorder.Over(storage, claims), host.Services.GetRequiredService<WebhookOptions>(), host.Clock, engine: host.Services.GetRequiredService<QueryEngine>(),
            access: host.Services.GetRequiredService<AccessOptions>()).RunAsync(Ct);

        Assert.Contains(1, claims);
        Assert.InRange(claims.Skip(claims.LastIndexOf(1)).Max(), 64, WebhookDispatcher.BatchSize);
        Assert.True(claims.Count < 40, $"claims of {string.Join(", ", claims)} events");

        await using var db = await TestDb.OpenAsync(host);
        // In the order they were inserted: by transaction, then by statement in it.
        var inserted = (await Database.ScalarTextAsync(host, db.Of(
            "SELECT string_agg(payload #>> '{data,entryId}', ',' ORDER BY xmin::text::bigint, cmin::text::int) FROM aronia.webhook_deliveries WHERE webhook_id = $1::uuid",
            "SELECT group_concat(payload ->> '$.data.entryId', ',' ORDER BY rowid) FROM webhook_deliveries WHERE webhook_id = $1"), webhook))!.Split(',');
        Assert.Equal(pages, inserted);
        var items = await DeliveriesAsync(host, webhook, d => d.Count == 41);
        Assert.All(items, d =>
        {
            Assert.Equal(EntryOf(d) == pages[20] ? "documentTooLarge" : null, (string?)Data(d)["documentReason"]);
            Assert.Equal(EntryOf(d) == pages[20], Data(d)["document"] is null);
        });
    }

    [Fact]
    public async Task A_document_of_more_than_a_million_characters_goes_out_as_ids_whether_its_own_content_or_what_it_expands()
    {
        await using var host = await StartAsync();
        async Task<string> HeroAsync(int length) => await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = new string('h', length) } });
        var shared = await HeroAsync(400_000);
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await WebhookAsync(host, new JsonObject { ["name"] = "pages", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document" });
        async Task<string> PageAsync(string slug, params JsonNode[] sections) =>
            await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: root, extra: new JsonObject { ["sections"] = new JsonArray(sections) }));
        JsonNode Shared() => new JsonObject { ["type"] = "hero", ["ref"] = shared };
        JsonNode Own(int length) => new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = new string('o', length) } };
        var fits = await PageAsync("fits", Shared(), Own(400_000));
        var expands = await PageAsync("expands", Shared(), Shared(), Shared());
        var own = await PageAsync("own", Own(500_000), Own(500_000));
        var last = await PageAsync("last", Own(10));
        var items = await DeliveriesAsync(host, webhook, d => d.Count == 4);
        Assert.Equal([(fits, null), (expands, "documentTooLarge"), (own, "documentTooLarge"), (last, null)],
            pages(items, [fits, expands, own, last]));

        static IEnumerable<(string, string?)> pages(List<JsonObject> items, string[] ids) => ids.Select(id =>
        {
            var data = Data(items.Single(d => EntryOf(d) == id));
            Assert.Equal(data["documentReason"] is null, data["document"] is JsonObject);
            return (id, (string?)data["documentReason"]);
        });
    }

    [Fact]
    public async Task Large_deliveries_are_claimed_a_few_at_a_time_and_one_larger_than_a_claim_is_sent_alone()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var webhook = Guid.Parse(await WebhookAsync(host, new JsonObject { ["name"] = "pages", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.published") }));
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        // The second is larger than a claim, as an earlier version could store it.
        int[] sizes = [1_500_000, 5_000_000, 1_500_000, 1_500_000, 1_500_000, 10, 10];
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Platform.InsertDeliveriesAsync([.. sizes.Select((size, i) => new DeliveryRow(Guid.NewGuid(), webhook, $"msg_{i}", null, "entry.published",
                new JsonObject { ["text"] = new string('x', size) }, DeliveryStates.Pending, 0, now.AddSeconds(i - 100), null, null, null, null, now, null))], Ct);
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            async Task<string> ClaimAsync(int limit) =>
                string.Join(' ', (await session.Platform.ClaimDeliveriesAsync(now, now.AddMinutes(1), limit, WebhookSender.ClaimSize, Ct)).Select(d => d.MessageId).Order());
            Assert.Equal("msg_0", await ClaimAsync(20));
            Assert.Equal("msg_1", await ClaimAsync(20));
            Assert.Equal("msg_2 msg_3", await ClaimAsync(20));
            Assert.Equal("msg_4 msg_5", await ClaimAsync(2));
            Assert.Equal("msg_6", await ClaimAsync(20));
            Assert.Equal("", await ClaimAsync(20));
        } // rolled back

        Assert.Equal(sizes.Length, await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct));
        Assert.Equal(sizes.Select((size, i) => ($"msg_{i}", size)), receiver.Requests.Select(r => (r.Headers["webhook-id"], ((string)JsonNode.Parse(r.Body)!["text"]!).Length)).Order());
    }
}
