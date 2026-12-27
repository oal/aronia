using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>What the test module's event handler saw.</summary>
public sealed class ModuleEventProbe
{
    public ConcurrentQueue<LoggedEvent> Events { get; } = new();
}

/// <summary>Handles every event of the test module's area, with every reserved filter present.</summary>
public sealed class ModuleEventHandler(ModuleEventProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.moduleEvents", ["testmodule.*"])
    {
        Sites = ["main"], Types = ["article"], Locales = ["en"], MaxAttempts = 1,
    };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Events.Enqueue(e);
        return Task.CompletedTask;
    }
}

/// <summary>What a handler that emits a module event saw.</summary>
public sealed class ModuleEmitterProbe
{
    public ConcurrentQueue<LoggedEvent> Events { get; } = new();
}

/// <summary>A handler on the test module's area that emits a test module event of its own.</summary>
public sealed class EmittingModuleEventHandler(ModuleEmitterProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.moduleEmitter", ["testmodule.*"]) { MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Events.Enqueue(e);
        if (EventPayloads.Text(e.Event.Payload["message"]) != "start")
        {
            return;
        }
        var catalog = context.Services.GetRequiredService<EventCatalog>();
        var access = context.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        await catalog.AppendAsync(context.Session, TestModuleEvents.Submitted, null, null, Actor.ForCode(Definition.Name, access),
            new TestModuleEventPayload("emitted-by-handler"), TestModuleJsonContext.Default.TestModuleEventPayload,
            context.Clock.GetUtcNow(), cancellationToken: cancellationToken);
    }
}

/// <summary>A module's endpoint that writes a row and emits a registered event type in the same transaction.</summary>
public sealed class TestModuleEmitEndpoint : IAroniaEndpoints
{
    /// <summary>The actor id of the row the endpoint writes, for tests.</summary>
    public const string RowActor = "test-module-endpoint";

    public void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/test-module/emit-endpoint", async (HttpContext http) =>
        {
            var message = http.Request.Query["message"].ToString();
            var fail = http.Request.Query["fail"] == "1";
            var services = http.RequestServices;
            var storage = services.GetRequiredService<IStorage>();
            var catalog = services.GetRequiredService<EventCatalog>();
            var clock = services.GetRequiredService<TimeProvider>();
            var access = services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
            var now = clock.GetUtcNow();
            await using var session = await storage.BeginAsync(http.RequestAborted);
            await session.Operations.InsertIdempotencyAsync(
                new IdempotencyRow(RowActor, message, "testModule.emitEndpoint", "endpoint", null, now, now.AddHours(1)), http.RequestAborted);
            await catalog.AppendAsync(session, TestModuleEvents.Submitted, null, null, Actor.ForCode("testmodule.endpoint", access), new TestModuleEventPayload(message),
                TestModuleJsonContext.Default.TestModuleEventPayload, now, cancellationToken: http.RequestAborted);
            if (fail)
            {
                await session.RollbackAsync(http.RequestAborted);
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await session.CommitAsync(http.RequestAborted);
            await http.Response.WriteAsync(message, http.RequestAborted);
        });
}

/// <summary>
/// Event types from a module (issue 835): a module registers its event types with <c>cms.AddEventTypes</c>; the catalog is
/// the host's service; webhooks and event handlers match them; the admin's form lists them; a stored webhook survives its
/// module's absence; a module event is pruned by its retention class.
/// </summary>
public sealed class ModuleEventTypeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>When true, the host's configure leaves the module's event types out, as a rolling deploy would.</summary>
    private static readonly AsyncLocal<bool> WithoutModule = new();

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, Action<AroniaBuilder>? configure = null,
        AroniaPostgres? server = null, bool defaultModuleHandler = true) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>()
                .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default);
            if (!WithoutModule.Value)
            {
                cms.AddEventTypes(TestModuleEvents.Registered);
            }
            cms.Services.AddSingleton<ModuleEventProbe>();
            cms.Services.AddSingleton<IAroniaEndpoints, TestModuleEmitEndpoint>();
            if (defaultModuleHandler)
            {
                cms.AddEventHandler<ModuleEventHandler>();
            }
            configure?.Invoke(cms);
        }, configuration: configuration, server: server);

    private static async Task<AroniaTestHost> RestartWithoutModuleAsync(AroniaTestHost host)
    {
        WithoutModule.Value = true;
        try
        {
            return await host.RestartAsync();
        }
        finally
        {
            WithoutModule.Value = false;
        }
    }

    private static async Task<string> CreateWebhookAsync(AroniaTestHost host, string name, params string[] events) =>
        await CreateWebhookAtAsync(host, name, "http://127.0.0.1:9/hook", events);

    private static async Task<string> CreateWebhookAtAsync(AroniaTestHost host, string name, string url, params string[] events)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["url"] = url,
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode)e)]),
        };
        return (string)(await host.Authoring.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    private static async Task<string> CreateDocumentWebhookAtAsync(AroniaTestHost host, string name, string url, params string[] events)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["url"] = url,
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode)e)]),
            ["include"] = "document",
        };
        return (string)(await host.Authoring.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
    }

    /// <summary>A payload of <paramref name="depth"/> nested JSON objects (the root object is level 1).</summary>
    private static JsonObject DeepPayload(int depth)
    {
        JsonNode node = JsonValue.Create("leaf");
        for (var i = 0; i < depth; i++)
        {
            node = new JsonObject { ["a"] = node };
        }
        return (JsonObject)node;
    }

    /// <summary>The deepest JSON container in <paramref name="node"/>, counting a root object as 1.</summary>
    private static int JsonDepth(JsonNode? root)
    {
        var deepest = 0;
        var stack = new Stack<(JsonNode? Node, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    depth++;
                    foreach (var (_, child) in obj)
                    {
                        stack.Push((child, depth));
                    }
                    break;
                case JsonArray array:
                    depth++;
                    foreach (var child in array)
                    {
                        stack.Push((child, depth));
                    }
                    break;
            }
            deepest = Math.Max(deepest, depth);
        }
        return deepest;
    }

    private static async Task AppendStoredEventAsync(AroniaTestHost host, string type, Guid? entryId, JsonObject? payload = null)
    {
        var now = host.Clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % 10));
        var record = new EventRecord(Guid.CreateVersion7(now), type, EventRetention.Audit, entryId, null, Actor.System.ToRef(), payload ?? new JsonObject(), [], now);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await session.Events.AppendAsync([record], Ct);
        await session.CommitAsync(Ct);
        await host.WaitForEventsAsync(Ct);
    }

    private static async Task<List<JsonObject>> DeliveriesAsync(AroniaTestHost host, string webhook)
    {
        var items = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        return [.. items.Select(i => (JsonObject)i!)];
    }

    /// <summary>A stored webhook with <c>include: document</c> and the given event pattern (default <c>*</c>), which the API refuses.</summary>
    private static async Task<string> CreateStoredDocumentWebhookAsync(AroniaTestHost host, string name, string pattern = "*")
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["url"] = "http://127.0.0.1:9/hook",
            ["events"] = new JsonArray("entry.published"),
            ["include"] = "document",
        };
        var id = (string)(await host.Authoring.PostJson("webhooks", body)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var row = await session.Platform.GetWebhookAsync(Guid.Parse(id), Ct) ?? throw new InvalidOperationException("The webhook wasn't stored.");
            await session.Platform.UpdateWebhookAsync(row with { Events = [pattern], Where = null, Select = null, Visibility = null }, Ct);
            await session.CommitAsync(Ct);
        }
        return id;
    }

    /// <summary>Each reserved payload name holding a number, an object, arrays (including wrong kinds in them), null and a nested array.</summary>
    private static IEnumerable<JsonObject> MalformedPayloads()
    {
        var names = new[] { "site", "type", "locale", "locales", "entries", "moved" };
        Func<JsonNode?>[] values =
        [
            () => JsonValue.Create(5),
            () => new JsonObject { ["code"] = "en" },
            () => new JsonArray(JsonValue.Create(5)),
            () => new JsonArray(new JsonObject { ["code"] = "en" }),
            () => new JsonArray(new JsonObject { ["type"] = 5 }),
            () => new JsonArray(new JsonObject { ["entry"] = 5 }),
            () => null,
            () => new JsonArray(new JsonArray(JsonValue.Create(5))),
        ];
        foreach (var name in names)
        {
            foreach (var value in values)
            {
                yield return new JsonObject { [name] = value() };
            }
        }
    }

    private static async Task EmitMalformedAsync(AroniaTestHost host)
    {
        foreach (var payload in MalformedPayloads())
        {
            await host.ExecuteAsync(new Echo { Message = "malformed", Emit = "submitted", Payload = payload });
        }
    }

    [Fact]
    public async Task A_module_registers_and_emits_a_type_that_webhooks_by_name_and_pattern_and_a_handler_each_get_once()
    {
        await using var host = await StartAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var byName = await CreateWebhookAsync(host, "module-by-name", "testmodule.submitted");
        var byPattern = await CreateWebhookAsync(host, "module-by-pattern", "testmodule.*");
        var all = await CreateWebhookAsync(host, "module-all", "*");
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        // The test module's operation registers its type and emits it in its own transaction.
        (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "hello", ["emit"] = "submitted" })).Expect(HttpStatusCode.OK);
        await host.WaitForEventsAsync(Ct);
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        Assert.True(await dispatcher.RunAsync(Ct) > 0);
        foreach (var id in new[] { byName, byPattern, all })
        {
            var items = await DeliveriesAsync(host, id);
            var delivery = Assert.Single(items, d => (string?)d["type"] == "testmodule.submitted");
            Assert.Equal("hello", (string?)delivery["payload"]!["data"]!["payload"]!["message"]);
        }
        Assert.Equal(0, await dispatcher.RunAsync(Ct));

        // The event handler gets it once too.
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        var handled = Assert.Single(host.Services.GetRequiredService<ModuleEventProbe>().Events);
        Assert.Equal("testmodule.submitted", handled.Event.Type);
        Assert.Equal(EventRetention.Audit, handled.Event.Retention);
        Assert.Equal("hello", handled.Event.Payload["message"]?.GetValue<string>());
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task Events_types_lists_a_module_type_with_both_labels_and_documents_are_refused_for_it()
    {
        await using var host = await StartAsync();
        var types = (await host.Authoring.GetJson("events/types")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var submitted = types.Single(t => (string?)t!["name"] == "testmodule.submitted")!;
        Assert.Equal("audit", (string?)submitted["retention"]);
        Assert.Equal("none", (string?)submitted["document"]);
        Assert.False((bool)submitted["entry"]!);
        Assert.Equal("Test module submitted", (string?)submitted["label"]!["en"]);
        Assert.Equal("Testmodul sendt", (string?)submitted["label"]!["nb"]);
        var draft = types.Single(t => (string?)t!["name"] == "testmodule.draftNote")!;
        Assert.Equal("draft", (string?)draft["retention"]);
        Assert.Equal("none", (string?)draft["document"]);

        foreach (var pattern in new[] { "testmodule.submitted", "testmodule.*" })
        {
            var refused = (await host.Authoring.PostJson("webhooks", new JsonObject
            {
                ["name"] = "module-documents-" + pattern,
                ["url"] = "http://127.0.0.1:9/hook",
                ["events"] = new JsonArray(pattern),
                ["include"] = "document",
            })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("usage", (string?)refused["code"]);
            Assert.Equal("badInput", (string?)refused["reason"]);
            Assert.Contains("aren't about one entry", (string?)refused["detail"] ?? "", StringComparison.Ordinal);
            Assert.Contains(pattern, (string?)refused["detail"] ?? "", StringComparison.Ordinal);
            Assert.Contains("only entry events carry documents", (string?)refused["detail"] ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_host_refuses_a_duplicate_core_invalid_unlabelled_or_core_area_event_type()
    {
        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: cms => cms.AddEventTypes(
            new ModuleEventType("testmodule.dupe", EventRetention.Audit, "First label", "Første etikett"),
            new ModuleEventType("testmodule.dupe", EventRetention.Audit, "Second label", "Andre etikett"))));
        Assert.Contains("registered twice", duplicate.Message, StringComparison.Ordinal);

        var core = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: cms => cms.AddEventTypes(
            new ModuleEventType("entry.created", EventRetention.Audit, "Entry created", "Oppføring opprettet"))));
        Assert.Contains("one of the core's", core.Message, StringComparison.Ordinal);

        foreach (var invalid in new[] { "form2.submitted", "form.v2", "Form.Submitted", "form.*", "form.submitted.extra" })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: cms => cms.AddEventTypes(
                new ModuleEventType(invalid, EventRetention.Audit, "Label", "Etikett"))));
            Assert.Contains(invalid, refused.Message, StringComparison.Ordinal);
            Assert.Contains("isn't a valid name", refused.Message, StringComparison.Ordinal);
            Assert.Contains("lower-case letters", refused.Message, StringComparison.Ordinal);
        }

        var coreArea = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: cms => cms.AddEventTypes(
            new ModuleEventType("entry.somethingNew", EventRetention.Audit, "Something new", "Noe nytt"))));
        Assert.Contains("entry.somethingNew", coreArea.Message, StringComparison.Ordinal);
        Assert.Contains("core area 'entry'", coreArea.Message, StringComparison.Ordinal);
        Assert.Contains("isn't one of Aronia's core event areas", coreArea.Message, StringComparison.Ordinal);
        Assert.Contains("newer Aronia", coreArea.Message, StringComparison.Ordinal);
        Assert.Contains("stored webhooks", coreArea.Message, StringComparison.Ordinal);

        foreach (var (en, nb) in new[] { ("", "Etikett"), (" ", "Etikett"), ("Label", ""), ("Label", "  ") })
        {
            var unlabelled = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: cms => cms.AddEventTypes(
                new ModuleEventType("testmodule.unlabelled", EventRetention.Audit, en, nb))));
            Assert.Contains("needs a label in English and Norwegian", unlabelled.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_stored_webhook_whose_module_is_gone_stays_and_delivers_nothing_for_that_type()
    {
        var host = await StartAsync();
        await using (host)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await CreateWebhookAsync(host, "form-hook", "testmodule.submitted");
            var restarted = await RestartWithoutModuleAsync(host);
            await using (restarted)
            {
                Assert.False(restarted.Services.GetRequiredService<EventCatalog>().Knows("testmodule.submitted"));
                var view = (await restarted.Authoring.GetJson($"webhooks/{id}")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal(["testmodule.submitted"], view["events"]!.AsArray().Select(e => (string?)e).ToList());
                var types = (await restarted.Authoring.GetJson("events/types")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
                Assert.DoesNotContain(types, t => (string?)t!["name"] == "testmodule.submitted");

                restarted.Clock.Advance(TimeSpan.FromSeconds(1));
                await restarted.WaitForEventsAsync(Ct);
                await restarted.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
                Assert.Empty(await DeliveriesAsync(restarted, id));
            }
        }
    }

    [Fact]
    public async Task Events_of_a_module_type_reach_consumers_on_a_host_without_the_module()
    {
        var host = await StartAsync();
        await using (host)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var id = await CreateWebhookAsync(host, "form-hook", "testmodule.*");
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "from-the-module-host", ["emit"] = "submitted" })).Expect(HttpStatusCode.OK);
            await host.WaitForEventsAsync(Ct);

            var restarted = await RestartWithoutModuleAsync(host);
            await using (restarted)
            {
                Assert.False(restarted.Services.GetRequiredService<EventCatalog>().Knows("testmodule.submitted"));
                Assert.True(await restarted.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct) > 0);
                var delivery = Assert.Single(await DeliveriesAsync(restarted, id), d => (string?)d["type"] == "testmodule.submitted");
                Assert.Equal("from-the-module-host", (string?)delivery["payload"]!["data"]!["payload"]!["message"]);
                Assert.Equal(1, await restarted.RunEventHandlersAsync(cancellationToken: Ct));
                var handled = Assert.Single(restarted.Services.GetRequiredService<ModuleEventProbe>().Events);
                Assert.Equal("from-the-module-host", handled.Event.Payload["message"]?.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task A_stored_document_webhook_with_a_wildcard_treats_a_module_type_alike_with_or_without_the_module()
    {
        async Task<int> CountAsync(bool withoutModule)
        {
            var host = await StartAsync();
            await using (host)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                var id = await CreateStoredDocumentWebhookAsync(host, "stored-document");
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                await host.ExecuteAsync(new Echo { Message = "module-event", Emit = "submitted" });
                await host.WaitForEventsAsync(Ct);
                if (withoutModule)
                {
                    var restarted = await RestartWithoutModuleAsync(host);
                    await using (restarted)
                    {
                        Assert.False(restarted.Services.GetRequiredService<EventCatalog>().Knows("testmodule.submitted"));
                        await restarted.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
                        return (await DeliveriesAsync(restarted, id)).Count(d => (string?)d["type"] == "testmodule.submitted");
                    }
                }
                await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
                return (await DeliveriesAsync(host, id)).Count(d => (string?)d["type"] == "testmodule.submitted");
            }
        }

        var withModule = await CountAsync(withoutModule: false);
        var without = await CountAsync(withoutModule: true);
        Assert.Equal(withModule, without);
        Assert.Equal(0, withModule);
    }

    [Fact]
    public async Task A_module_operation_and_endpoint_emit_in_their_transaction_and_an_unregistered_type_fails_clearly()
    {
        await using var host = await StartAsync();
        (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "from-operation", ["emit"] = "submitted" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "rolled-back", ["emit"] = "submitted", ["failAfterEmit"] = true }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        await host.WaitForEventsAsync(Ct);
        Assert.Equal(1, await Database.CountEventsAsync(host, "testmodule.submitted"));

        using var root = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/") };
        using (var answer = await root.PostAsync("/test-module/emit-endpoint?message=from-endpoint", null, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }
        await host.WaitForEventsAsync(Ct);
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.NotNull(await read.Operations.GetIdempotencyAsync(TestModuleEmitEndpoint.RowActor, "from-endpoint", host.Clock.GetUtcNow(), Ct));
        }
        var logged = await host.Services.GetRequiredService<IStorage>().EventLog.ReadAsync(EventCursor.Start, 10_000, Ct);
        var moduleEvents = logged.Where(e => e.Event.Type == "testmodule.submitted").Select(e => e.Event).ToList();
        Assert.Equal(2, moduleEvents.Count);
        Assert.Contains(moduleEvents, e => e.Payload["message"]?.GetValue<string>() == "from-operation");
        Assert.Contains(moduleEvents, e => e.Payload["message"]?.GetValue<string>() == "from-endpoint");
        Assert.All(moduleEvents, e => Assert.Equal(EventRetention.Audit, e.Retention));

        using (var rolledBack = await root.PostAsync("/test-module/emit-endpoint?message=rolled-back-endpoint&fail=1", null, Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rolledBack.StatusCode);
        }
        await host.WaitForEventsAsync(Ct);
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.Null(await read.Operations.GetIdempotencyAsync(TestModuleEmitEndpoint.RowActor, "rolled-back-endpoint", host.Clock.GetUtcNow(), Ct));
        }
        var after = await host.Services.GetRequiredService<IStorage>().EventLog.ReadAsync(EventCursor.Start, 10_000, Ct);
        Assert.Equal(2, after.Count(e => e.Event.Type == "testmodule.submitted"));
        Assert.DoesNotContain(after, e => e.Event.Payload["message"]?.GetValue<string>() == "rolled-back-endpoint");

        WithoutModule.Value = true;
        AroniaTestHost? withoutModule;
        try
        {
            withoutModule = await StartAsync();
        }
        finally
        {
            WithoutModule.Value = false;
        }
        await using (withoutModule)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                withoutModule.ExecuteAsync(new Echo { Message = "unregistered", Emit = "submitted" }));
            Assert.Contains("isn't registered", refused.Message, StringComparison.Ordinal);
            Assert.Equal(0, await Database.CountEventsAsync(withoutModule, "testmodule.submitted"));
        }
    }

    [Fact]
    public async Task Consumers_move_past_malformed_module_payloads_and_handle_the_next_event()
    {
        await using var host = await StartAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var moduleWebhook = await CreateWebhookAsync(host, "malformed-modules", "testmodule.*");
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var row = await session.Platform.GetWebhookAsync(Guid.Parse(moduleWebhook), Ct);
            await session.Platform.UpdateWebhookAsync(row! with { Sites = ["main"], Types = ["article"], Locales = ["en"] }, Ct);
            await session.CommitAsync(Ct);
        }
        var docsWebhook = await CreateStoredDocumentWebhookAsync(host, "malformed-docs", "testmodule.*");
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        var payloads = MalformedPayloads().ToList();
        await EmitMalformedAsync(host);
        await host.ExecuteAsync(new Echo { Message = "ordinary-after-malformed", Emit = "submitted" });
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("after-malformed", "After malformed payloads", site: "main"));
        await host.WaitForEventsAsync(Ct);

        // The webhook dispatcher and document reading.
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        Assert.True(await dispatcher.RunAsync(Ct) > 0);
        Assert.Equal(0, await dispatcher.RunAsync(Ct));
        var deliveries = await DeliveriesAsync(host, moduleWebhook);
        Assert.Equal(payloads.Count + 1, deliveries.Count(d => (string?)d["type"] == "testmodule.submitted"));
        Assert.Single(deliveries, d => (string?)d["type"] == "testmodule.submitted" && (string?)d["payload"]!["data"]!["payload"]!["message"] == "ordinary-after-malformed");
        Assert.Empty(await DeliveriesAsync(host, docsWebhook));

        // The event handlers, with every reserved filter present.
        var probe = host.Services.GetRequiredService<ModuleEventProbe>();
        Assert.True(await host.RunEventHandlersAsync(cancellationToken: Ct) > 0);
        Assert.Equal(payloads.Count + 1, probe.Events.Count);
        Assert.Contains(probe.Events, e => EventPayloads.Text(e.Event.Payload["message"]) == "ordinary-after-malformed");
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));

        // The search indexer reads every event's ids, malformed or module-only alike.
        var search = host.Services.GetRequiredService<SearchIndexer>();
        Assert.True(await search.RunAsync(Ct) > 0);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(entry)));
        Assert.Equal(0, await search.RunAsync(Ct));

        // The sync feed and the change feed.
        var sync = (await host.Authoring.GetJson("sync/changes?limit=500")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(sync["items"]!.AsArray(), i => (string?)i!["entry"] == entry);
        var syncAfter = (await host.Authoring.GetJson("sync/changes?since=" + Uri.EscapeDataString((string)sync["next"]!))).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(syncAfter["items"]!.AsArray());
        var feed = (await host.Query.GetJson("feed?site=main&limit=500")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(feed["items"]!.AsArray(), i => (string?)i!["id"] == entry);
        var feedAfter = (await host.Query.GetJson("feed?site=main&since=" + Uri.EscapeDataString((string)feed["next"]!))).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(feedAfter["items"]!.AsArray());
    }

    [Fact]
    public async Task The_vector_indexer_moves_past_malformed_module_payloads_and_indexes_the_next_entry()
    {
        var provider = new ConceptEmbeddings(32);
        await using var host = await StartAsync(server: await AroniaPostgres.GetVectorAsync(), configure: cms =>
        {
            cms.AddVectorSearch(o =>
            {
                o.Model = "module-payloads";
                o.Dimensions = 32;
                o.ChunkCharacters = 1500;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                o.Candidates = 200;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        });
        await EmitMalformedAsync(host);
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("after-vector", "After vector malformed payloads", site: "main"));
        await host.WaitForEventsAsync(Ct);
        var indexer = host.Services.GetRequiredService<VectorIndexer>();
        Assert.True(await indexer.RunAsync(Ct) > 0);
        Assert.Equal(0, await indexer.RunAsync(Ct));
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1", Guid.Parse(entry)) > 0);
    }

    [Fact]
    public async Task A_payload_at_the_limit_is_delivered_and_a_deeper_or_duplicate_one_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await CreateWebhookAtAsync(host, "depth", receiver.Url(), "testmodule.submitted");
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        await host.ExecuteAsync(new Echo { Message = "at-limit", Emit = "submitted", Payload = DeepPayload(EventCatalog.MaxPayloadDepth) });
        var tooDeep = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ExecuteAsync(new Echo
        {
            Message = "too-deep", Emit = "submitted", Payload = DeepPayload(EventCatalog.MaxPayloadDepth + 1),
        }));
        Assert.Contains("testmodule.submitted", tooDeep.Message, StringComparison.Ordinal);
        Assert.Contains(EventCatalog.MaxPayloadDepth.ToString(CultureInfo.InvariantCulture), tooDeep.Message, StringComparison.Ordinal);

        using var duplicate = JsonDocument.Parse("""{"site":"a","site":"b"}""");
        var twice = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ExecuteAsync(new Echo
        {
            Message = "twice", Emit = "submitted", Element = duplicate.RootElement,
        }));
        Assert.Contains("testmodule.submitted", twice.Message, StringComparison.Ordinal);
        Assert.Contains("twice", twice.Message, StringComparison.Ordinal);

        // The other ways to emit refuse by the same check.
        var catalog = host.Services.GetRequiredService<EventCatalog>();
        var actor = Actor.ForCode("testmodule.test", host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>());
        Assert.Throws<InvalidOperationException>(() => catalog.Record(TestModuleEvents.Submitted, null, null, actor,
            DeepPayload(EventCatalog.MaxPayloadDepth + 1), AroniaJson.Context.JsonObject, host.Clock.GetUtcNow()));
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var appended = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AppendAsync(session, TestModuleEvents.Submitted, null, null, actor,
                DeepPayload(EventCatalog.MaxPayloadDepth + 1), AroniaJson.Context.JsonObject, host.Clock.GetUtcNow(), cancellationToken: Ct).AsTask());
            Assert.Contains("testmodule.submitted", appended.Message, StringComparison.Ordinal);
            await session.RollbackAsync(Ct);
        }

        await host.WaitForEventsAsync(Ct);
        Assert.Equal(1, await Database.CountEventsAsync(host, "testmodule.submitted"));
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        Assert.True(await dispatcher.RunAsync(Ct) > 0);
        Assert.Equal(1, await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct));
        var sent = Assert.Single(receiver.Requests);
        Assert.Equal("testmodule.submitted", (string?)JsonNode.Parse(sent.Body)!["type"]);
        var delivery = Assert.Single(await DeliveriesAsync(host, webhook));
        Assert.Equal("succeeded", (string?)delivery["state"]);
    }

    [Fact]
    public async Task A_stored_64_level_event_is_dispatched_and_delivered_beside_an_unrelated_webhook()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var deepHook = await CreateWebhookAtAsync(host, "deep", receiver.Url(), "testmodule.submitted");
        var otherHook = await CreateWebhookAtAsync(host, "other", receiver.Url(), "entry.published");
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        // An older Aronia accepted a 64-level payload and stored its delivery two levels deeper: rows already written
        // must still be read, and one must not stop an unrelated webhook's delivery.
        await AppendStoredEventAsync(host, "testmodule.submitted", null, DeepPayload(64));
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await host.WaitForEventsAsync(Ct);
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        Assert.True(await dispatcher.RunAsync(Ct) > 0);
        Assert.Equal(0, await dispatcher.RunAsync(Ct));

        var sender = host.Services.GetRequiredService<WebhookSender>();
        Assert.Equal(2, await sender.RunAsync(Ct));
        Assert.Equal(0, await sender.RunAsync(Ct));
        var bodies = receiver.Requests.Select(r => JsonNode.Parse(r.Body, documentOptions: StoredJson.Options)!.AsObject()).ToList();
        var deepBody = Assert.Single(bodies, b => (string?)b["type"] == "testmodule.submitted");
        Assert.Equal(66, JsonDepth(deepBody));
        Assert.Single(bodies, b => (string?)b["type"] == "entry.published");

        using (var answer = await host.Authoring.GetAsync($"webhooks/{deepHook}/deliveries?payloads=true", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            var listing = JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct), documentOptions: StoredJson.Options)!.AsObject();
            var item = (JsonObject)Assert.Single(listing["items"]!.AsArray())!;
            Assert.Equal("succeeded", (string?)item["state"]);
            Assert.Equal(66, JsonDepth((JsonObject)item["payload"]!));
        }
        using (var answer = await host.Authoring.GetAsync($"webhooks/{otherHook}/deliveries", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }
    }

    [Fact]
    public async Task A_document_with_a_60_level_raw_field_is_delivered_and_listed()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = await CreateDocumentWebhookAtAsync(host, "deep-document", receiver.Url(), "entry.published");
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("deep-doc", "Deep document", site: "main",
            extra: new JsonObject { ["extra"] = DeepPayload(60) }));
        await host.WaitForEventsAsync(Ct);
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        Assert.True(await dispatcher.RunAsync(Ct) > 0);
        Assert.Equal(0, await dispatcher.RunAsync(Ct));
        var sender = host.Services.GetRequiredService<WebhookSender>();
        Assert.Equal(1, await sender.RunAsync(Ct));
        Assert.Equal(0, await sender.RunAsync(Ct));

        var sent = Assert.Single(receiver.Requests);
        var body = JsonNode.Parse(sent.Body, documentOptions: StoredJson.Options)!.AsObject();
        Assert.Equal("published", (string?)body["data"]!["document"]!["source"]);
        Assert.Equal("Deep document", (string?)body["data"]!["document"]!["body"]!["fields"]!["heading"]);
        Assert.True(JsonDepth(body) > 64);

        using var answer = await host.Authoring.GetAsync($"webhooks/{webhook}/deliveries?payloads=true", Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var listing = JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct), documentOptions: StoredJson.Options)!.AsObject();
        var item = (JsonObject)Assert.Single(listing["items"]!.AsArray())!;
        Assert.Equal("succeeded", (string?)item["state"]);
        Assert.Equal("published", (string?)item["payload"]!["data"]!["document"]!["source"]);
    }

    [Fact]
    public async Task The_search_indexer_indexes_an_unknown_entry_event_type()
    {
        await using var host = await StartAsync();
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("unknown-search", "Unknown search", site: "main"));
        await host.WaitForEventsAsync(Ct);
        var search = host.Services.GetRequiredService<SearchIndexer>();
        Assert.True(await search.RunAsync(Ct) > 0);
        Assert.Equal(0, await search.RunAsync(Ct));
        var id = Guid.Parse(entry);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1", id));

        await Database.ExecuteAsync(host, "DELETE FROM aronia.search_documents WHERE entry_id = $1", id);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1", id));
        await AppendStoredEventAsync(host, "entry.fromNewerAronia", id);
        Assert.True(await search.RunAsync(Ct) > 0);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1", id));
    }

    [Fact]
    public async Task The_vector_indexer_indexes_an_unknown_entry_event_type()
    {
        var provider = new ConceptEmbeddings(32);
        await using var host = await StartAsync(server: await AroniaPostgres.GetVectorAsync(), configure: cms =>
        {
            cms.AddVectorSearch(o =>
            {
                o.Model = "unknown-entry-event";
                o.Dimensions = 32;
                o.ChunkCharacters = 1500;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                o.Candidates = 200;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        });
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("unknown-vector", "Unknown vector", site: "main"));
        await host.WaitForEventsAsync(Ct);
        var indexer = host.Services.GetRequiredService<VectorIndexer>();
        Assert.True(await indexer.RunAsync(Ct) > 0);
        Assert.Equal(0, await indexer.RunAsync(Ct));
        var id = Guid.Parse(entry);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1", id) > 0);

        await Database.ExecuteAsync(host, "DELETE FROM aronia.vector_chunks WHERE entry_id = $1", id);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1", id));
        await AppendStoredEventAsync(host, "entry.fromNewerAronia", id);
        Assert.True(await indexer.RunAsync(Ct) > 0);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1", id) > 0);
    }

    [Fact]
    public async Task A_handler_that_emits_its_own_module_event_runs_once()
    {
        await using var host = await StartAsync(defaultModuleHandler: false, configure: cms =>
        {
            cms.Services.AddSingleton<ModuleEmitterProbe>();
            cms.AddEventHandler<EmittingModuleEventHandler>();
        });
        await host.ExecuteAsync(new Echo { Message = "start", Emit = "submitted" });
        await host.WaitForEventsAsync(Ct);
        Assert.True(await host.RunEventHandlersAsync(cancellationToken: Ct) > 0);
        var handled = Assert.Single(host.Services.GetRequiredService<ModuleEmitterProbe>().Events);
        Assert.Equal("start", EventPayloads.Text(handled.Event.Payload["message"]));
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
        var logged = await host.Services.GetRequiredService<IStorage>().EventLog.ReadAsync(EventCursor.Start, 10_000, Ct);
        var emitted = Assert.Single(logged, e => e.Event.Type == "testmodule.submitted" && EventPayloads.Text(e.Event.Payload["message"]) == "emitted-by-handler").Event;
        Assert.Equal(Actor.CodePrefix + EmittingModuleEventHandler.Definition.Name, emitted.Actor.Id);
        Assert.Equal(ActorKind.System, emitted.Actor.Kind);
    }

    [Fact]
    public async Task A_module_event_type_is_pruned_by_its_retention_class_on_both_storages()
    {
        await using var host = await StartAsync();
        await host.ExecuteAsync(new Echo { Message = "old draft", Emit = "draft" });
        await host.ExecuteAsync(new Echo { Message = "old audit", Emit = "submitted" });
        await host.WaitForEventsAsync(Ct);
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        var recorded = await log.ReadAsync(EventCursor.Start, 10_000, Ct);
        Assert.Equal(EventRetention.Draft, recorded.Single(e => e.Event.Type == "testmodule.draftNote").Event.Retention);
        Assert.Equal(EventRetention.Audit, recorded.Single(e => e.Event.Type == "testmodule.submitted").Event.Retention);

        await Database.ExecuteAsync(host, "UPDATE aronia.events SET at = at - interval '100 days' WHERE type = 'testmodule.draftNote'");
        await host.ExecuteAsync(new Echo { Message = "fresh draft", Emit = "draft" });
        await host.ExecuteAsync(new RunJob { Job = "retention.prune" });
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(1, await Database.CountEventsAsync(host, "testmodule.draftNote"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "testmodule.submitted"));
    }
}
