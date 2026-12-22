using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Storage;

namespace Aronia.Webhooks;

/// <summary>Webhook settings (<c>Aronia:Webhooks</c>).</summary>
public sealed class WebhookOptions
{
    /// <summary>
    /// Whether webhooks may target private, loopback and link-local addresses. Null (the default) allows them in a
    /// development environment only, where the front end runs on localhost.
    /// </summary>
    public bool? AllowPrivateTargets { get; set; }

    /// <summary>Attempts per delivery before it is dead (default 8: about 2 hours of exponential backoff).</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>Consecutive failed attempts after which a webhook is disabled (default 20), once they also span <see cref="FailurePeriod"/>.</summary>
    public int FailureThreshold { get; set; } = 20;

    /// <summary>
    /// How long a webhook must have been failing, besides <see cref="FailureThreshold"/> attempts in a row, before it is
    /// disabled (default 24 hours): a receiver down for a while during a burst of publishing isn't switched off, and its
    /// deliveries catch up when it is back.
    /// </summary>
    public TimeSpan FailurePeriod { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long one attempt may take (default 10 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Cache tags per revalidation delivery; a publish with more is sent in several (default 250, which fits common CDN purge APIs).</summary>
    public int MaxTagsPerDelivery { get; set; } = 250;

    /// <summary>How often the delivery loop looks for work when nothing wakes it (default 2 seconds).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Webhooks declared in configuration, by name (<c>Aronia:Webhooks:Endpoints:{name}</c>): kept in step with the table at startup, read-only through the API.</summary>
    public Dictionary<string, ConfiguredWebhook> Endpoints { get; set; } = new(StringComparer.Ordinal);

    internal bool AllowsPrivate(string environment) => AllowPrivateTargets ?? environment == "development";
}

/// <summary>A webhook from configuration: where it goes, its secret (<c>whsec_…</c>), its kind and the events it gets.</summary>
public sealed class ConfiguredWebhook
{
    public string Url { get; set; } = "";

    public string Secret { get; set; } = "";

    /// <summary><c>events</c> (the default) or <c>revalidate</c>.</summary>
    public string Kind { get; set; } = WebhookKinds.Events;

    /// <summary>Event types for an <c>events</c> webhook (<c>entry.*</c> and <c>*</c> match by prefix); ignored for <c>revalidate</c>.</summary>
    public List<string> Events { get; set; } = [];

    /// <summary>Only events about these sites, entry types and locales (empty: all).</summary>
    public List<string> Sites { get; set; } = [];

    public List<string> Types { get; set; } = [];

    public List<string> Locales { get; set; } = [];

    /// <summary><c>document</c>: deliveries carry the document each event is about, read as the system (docs/spec/10-platform.md#documents-in-deliveries-m18-b).</summary>
    public string? Include { get; set; }

    /// <summary>The Query API's where in its JSON form, as text (configuration has no JSON values): <c>{"category":{"eq":"news"}}</c>.</summary>
    public string? Where { get; set; }

    /// <summary>The Query API's select for the document's body.</summary>
    public string? Select { get; set; }

    /// <summary><c>public</c>: deliver only what the public may read (restricted entries' events with ids only; fields with a visibility left out). Needs include.</summary>
    public string? Visibility { get; set; }
}

public static class WebhookKinds
{
    /// <summary>Each matching event, as it is in the log.</summary>
    public const string Events = "events";

    /// <summary>The cache tags of each publish, for framework adapters and CDN purges (docs/spec/07-frontend.md#caching-and-revalidation).</summary>
    public const string Revalidate = "revalidate";

    /// <summary>The message type of a revalidation delivery.</summary>
    public const string RevalidateType = "aronia.revalidate";

    /// <summary>The message type of <c>webhooks.test</c>.</summary>
    public const string TestType = "webhook.test";
}

/// <summary>Runs at startup after the system schema is migrated.</summary>
public interface IAroniaStartupTask
{
    Task RunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What to do instead in a site-only host (docs/spec/02-architecture.md#site-only-hosts-m19), once its database is ready:
    /// nothing unless the task reads something the site needs. It never writes; the host that manages the database does.
    /// </summary>
    Task RunSiteOnlyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Webhook payloads (docs/spec/10-platform.md#webhooks). Thin: the event's ids, type, actor, typed payload and cache
/// tags. Every body has the Standard Webhooks shape <c>{ "type", "timestamp", "data" }</c>.
/// </summary>
public static class WebhookPayloads
{
    /// <summary>
    /// An <c>events</c> webhook's message for one event. An entry event also carries the entry's effective
    /// <c>visibility</c> (M20-B) as it is when the event is dispatched (requirements that must all hold, each a list of
    /// names any of which admits a reader; empty for public), from <paramref name="visibilities"/>: a receiver building a
    /// public index drops what isn't public. An entry whose row is gone has none.
    /// </summary>
    public static JsonObject ForEvent(LoggedEvent logged, IReadOnlyDictionary<Guid, string>? visibilities = null)
    {
        ArgumentNullException.ThrowIfNull(logged);
        var data = new JsonObject
        {
            ["id"] = logged.Event.Id.ToString(),
            ["type"] = logged.Event.Type,
            ["at"] = Serialization.FieldJson.FormatInstant(logged.Event.At),
            ["entryId"] = logged.Event.EntryId?.ToString(),
            ["changesetId"] = logged.Event.ChangesetId?.ToString(),
            ["actor"] = JsonSerializer.SerializeToNode(logged.Event.Actor, Json.AroniaJson.Context.ActorRef),
            ["payload"] = logged.Event.Payload.DeepClone(),
            ["cacheTags"] = EventPayloads.Strings(logged.Event.CacheTags),
        };
        if (EventCatalog.IsEntryEvent(logged.Event.Type) && WebhookDocuments.EntryOf(logged.Event) is { } entry)
        {
            data["visibility"] = visibilities is not null && visibilities.TryGetValue(entry, out var stored)
                ? new JsonArray([.. Content.VisibilityRule.Parse(stored).Requirements.Select(r => (JsonNode)new JsonArray([.. r.Select(n => (JsonNode)n)]))])
                : null;
        }
        var message = new JsonObject
        {
            ["type"] = logged.Event.Type,
            ["timestamp"] = Serialization.FieldJson.FormatInstant(logged.Event.At),
            ["data"] = data,
        };
        DropProblemText(message);
        return message;
    }

    /// <summary>
    /// Takes a problem's words out of a <c>changeset.failed</c> message made from an event an earlier version wrote, whose
    /// payload has them as <c>detail</c>.
    /// </summary>
    internal static void DropProblemText(JsonObject message)
    {
        if (HasProblemText(message))
        {
            message["data"]!["payload"]!.AsObject().Remove("detail");
        }
    }

    internal static bool HasProblemText(JsonObject message) =>
        message["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == EventTypes.ChangesetFailed.Name &&
        message["data"] is JsonObject data && data["payload"] is JsonObject payload && payload.ContainsKey("detail");

    /// <summary>The effective visibility of the entries a batch's entry events name (M20-B), read once per batch.</summary>
    internal static async ValueTask<IReadOnlyDictionary<Guid, string>> VisibilitiesAsync(IStorageSession session, IReadOnlyList<LoggedEvent> events, CancellationToken ct)
    {
        var ids = events.Where(e => EventCatalog.IsEntryEvent(e.Event.Type)).Select(e => WebhookDocuments.EntryOf(e.Event)).OfType<Guid>().Distinct().ToList();
        return ids.Count == 0 ? new Dictionary<Guid, string>() : await session.Content.GetEffectiveVisibilitiesAsync(ids, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A <c>revalidate</c> webhook's messages for one event: its cache tags in parts of at most
    /// <paramref name="maxTags"/>. Entry events of a changeset publish are left out (the changeset's event carries every
    /// tag of the publish), so one publish is one revalidation.
    /// </summary>
    public static IReadOnlyList<JsonObject> ForRevalidation(LoggedEvent logged, int maxTags)
    {
        var e = logged.Event;
        if (e.CacheTags.Count == 0 || (e.ChangesetId is not null && e.Type.StartsWith("entry.", StringComparison.Ordinal)))
        {
            return [];
        }
        var parts = e.CacheTags.Chunk(Math.Max(1, maxTags)).ToList();
        return [.. parts.Select((tags, i) => new JsonObject
        {
            ["type"] = WebhookKinds.RevalidateType,
            ["timestamp"] = Serialization.FieldJson.FormatInstant(e.At),
            ["data"] = new JsonObject
            {
                ["tags"] = EventPayloads.Strings(tags),
                ["event"] = new JsonObject { ["id"] = e.Id.ToString(), ["type"] = e.Type, ["at"] = Serialization.FieldJson.FormatInstant(e.At) },
                ["part"] = i + 1,
                ["parts"] = parts.Count,
            },
        })];
    }

    /// <summary>Whether an <c>events</c> webhook gets an event: its type is subscribed (exactly, by <c>prefix.*</c> or <c>*</c>) and the filters match.</summary>
    public static bool Matches(WebhookRow webhook, EventRecord e)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        return EventFilters.Matches(webhook.Events, webhook.Sites, webhook.Types, webhook.Locales, e);
    }
}

/// <summary>
/// The webhook dispatcher (docs/spec/10-platform.md#webhooks): an event consumer (<see cref="Consumer"/>) that turns each
/// event into deliveries for the webhooks it matches (created no later than the event), with a message id per event, so
/// a batch processed again after a crash adds nothing twice. Deliveries are then sent by <see cref="WebhookSender"/>.
/// </summary>
public sealed class WebhookDispatcher(IStorage storage, WebhookOptions options, TimeProvider clock, Hosting.EnvironmentState? environment = null,
    Query.QueryEngine? engine = null, Operations.Access.AccessOptions? access = null, Schema.SchemaRegistry? registry = null, Hosting.SchemaFollower? follower = null)
{
    private readonly WebhookDocumentReader? _documents = engine is null ? null : new WebhookDocumentReader(storage, engine, access ?? new Operations.Access.AccessOptions());

    public const string Consumer = "webhooks";

    public const int BatchSize = 200;

    /// <summary>Dispatches everything after the consumer's cursor (nothing on a restored database until it is adopted). Returns how many events it read.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var processed = 0;
        if (environment is not null && !await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }
        // Not beside an applied model this host can't work beside (docs/spec/02-architecture.md#hosts-on-an-older-model).
        while (!cancellationToken.IsCancellationRequested && registry?.AcceptsWork != false)
        {
            await using var batch = await storage.EventLog.ClaimAsync(Consumer, BatchSize, cancellationToken).ConfigureAwait(false);
            if (batch is null || batch.Events.Count == 0)
            {
                return processed;
            }
            if (storage.IsShared && follower is not null)
            {
                // Another host may have applied a plan this one hasn't seen yet: deliveries carry documents by the applied model.
                await follower.FollowAsync(cancellationToken).ConfigureAwait(false);
                if (registry?.AcceptsWork == false)
                {
                    return processed;
                }
            }
            IReadOnlyList<WebhookRow> webhooks;
            IReadOnlyDictionary<Guid, string> visibilities = new Dictionary<Guid, string>();
            await using (var read = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                webhooks = [.. (await read.Platform.ListWebhooksAsync(cancellationToken).ConfigureAwait(false)).Where(w => w.Enabled)];
                if (webhooks.Any(w => w.Kind == WebhookKinds.Events))
                {
                    visibilities = await WebhookPayloads.VisibilitiesAsync(read, batch.Events, cancellationToken).ConfigureAwait(false);
                }
                await read.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            var deliveries = new List<DeliveryRow>();
            var now = clock.GetUtcNow();
            foreach (var logged in batch.Events)
            {
                if (logged.Event.CacheTags.Count > 0)
                {
                    WorkerTelemetry.CacheTagFanOut.Record(logged.Event.CacheTags.Count, new KeyValuePair<string, object?>("type", logged.Event.Type));
                }
                foreach (var webhook in webhooks.Where(w => w.CreatedAt <= logged.Event.At && w.Include is null))
                {
                    if (webhook.Kind == WebhookKinds.Revalidate)
                    {
                        var parts = WebhookPayloads.ForRevalidation(logged, options.MaxTagsPerDelivery);
                        for (var i = 0; i < parts.Count; i++)
                        {
                            deliveries.Add(NewDelivery(webhook, $"msg_{logged.Event.Id:N}" + (parts.Count > 1 ? $"_{i + 1}" : ""), logged.Event.Id, WebhookKinds.RevalidateType, parts[i], now));
                        }
                    }
                    else if (WebhookPayloads.Matches(webhook, logged.Event))
                    {
                        deliveries.Add(NewDelivery(webhook, $"msg_{logged.Event.Id:N}", logged.Event.Id, logged.Event.Type, WebhookPayloads.ForEvent(logged, visibilities), now));
                    }
                }
            }
            // Webhooks that carry documents: read in bulk for the batch, at dispatch (docs/spec/10-platform.md#documents-in-deliveries-m18-b).
            var documentWebhooks = webhooks.Where(w => w.Include is not null).ToList();
            IReadOnlyDictionary<Guid, string?> warnings = new Dictionary<Guid, string?>();
            if (documentWebhooks.Count > 0)
            {
                var documents = _documents ?? throw new InvalidOperationException("Aronia: webhooks that carry documents need the query engine.");
                var (more, found) = await documents.DeliverAsync(documentWebhooks, batch.Events, now, cancellationToken, visibilities).ConfigureAwait(false);
                deliveries.AddRange(more);
                warnings = found;
                // Inserted in the order of the events, whichever kind of webhook a delivery is for.
                var order = batch.Events.Select((e, i) => (e.Event.Id, i)).ToDictionary(x => x.Id, x => x.i);
                deliveries = [.. deliveries.OrderBy(d => d.EventId is { } id && order.TryGetValue(id, out var i) ? i : int.MaxValue)];
            }
            if (deliveries.Count > 0 || warnings.Count > 0)
            {
                await using var write = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
                if (deliveries.Count > 0)
                {
                    await write.Platform.InsertDeliveriesAsync(deliveries, cancellationToken).ConfigureAwait(false);
                }
                if (warnings.Count > 0)
                {
                    await write.Platform.SetWebhookDocumentWarningsAsync(warnings, now, cancellationToken).ConfigureAwait(false);
                }
                await write.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            await batch.AcknowledgeAsync(batch.Events[^1].Cursor, cancellationToken).ConfigureAwait(false);
            processed += batch.Events.Count;
        }
        return processed;
    }

    internal static DeliveryRow NewDelivery(WebhookRow webhook, string messageId, Guid? eventId, string type, JsonObject payload, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), webhook.Id, messageId, eventId, type, payload, DeliveryStates.Pending, 0, now, null, null, null, null, now, null);
}

/// <summary>
/// Sends webhook deliveries (docs/spec/10-platform.md#webhooks): claims due ones with <c>FOR UPDATE SKIP LOCKED</c> under a
/// lease, posts each signed body through <see cref="SafeHttp"/> (no private targets outside development, no redirects,
/// a timeout and a capped response read), once more at once when a kept-alive connection ends without any answer, and records the
/// outcome: succeeded on a 2xx, otherwise pending again with exponential backoff, dead after the last attempt. A webhook
/// whose consecutive failures reach the threshold is disabled.
/// </summary>
public sealed partial class WebhookSender : IDisposable
{
    private readonly IStorage _storage;
    private readonly WebhookOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<WebhookSender> _logger;
    private readonly HttpClient _http;

    /// <summary>Sends each request on a connection of its own, for one whose kept-alive connection the receiver had closed.</summary>
    private readonly HttpClient _newConnection;

    private readonly Hosting.EnvironmentState? _environment;
    private readonly Schema.SchemaRegistry? _registry;
    private readonly WebhookDocumentReader? _documents;

    /// <summary>The stored headers a warning was logged for, by webhook and name: one in the process's life, not one per attempt.</summary>
    private readonly ConcurrentDictionary<(Guid Webhook, string Header), bool> _warned = new();

    public WebhookSender(IStorage storage, WebhookOptions options, TimeProvider clock, ILogger<WebhookSender> logger, Operations.HostInfo? host = null,
        HttpMessageHandler? handler = null, Hosting.EnvironmentState? environment = null, Schema.SchemaRegistry? registry = null,
        Query.QueryEngine? engine = null, Operations.Access.AccessOptions? access = null)
    {
        _documents = engine is null ? null : new WebhookDocumentReader(storage, engine, access ?? new Operations.Access.AccessOptions());
        _registry = registry;
        _environment = environment;
        _storage = storage;
        _options = options;
        _clock = clock;
        _logger = logger;
        SocketsHttpHandler Handler() => WebhookExchange.Watch(SafeHttp.CreateHandler(options.AllowsPrivate(host?.Environment ?? "production"), options.Timeout));
        _http = Client(handler ?? Handler());
        var newConnection = Handler();
        newConnection.PooledConnectionLifetime = TimeSpan.Zero;
        _newConnection = Client(newConnection);
    }

    /// <summary>A client without a timeout of its own: an attempt has one for all it sends (<see cref="SendAsync"/>).</summary>
    private static HttpClient Client(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Aronia-Webhooks", "1.0"));
        return client;
    }

    /// <summary>Sends every due delivery (none on a restored database until it is adopted). Returns how many attempts it made.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var attempted = 0;
        if (_environment is not null && !await _environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }
        while (!cancellationToken.IsCancellationRequested && _registry?.AcceptsWork != false)
        {
            IReadOnlyList<DeliveryRow> claimed;
            Dictionary<Guid, WebhookRow> webhooks;
            await using (var session = await _storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                var now = _clock.GetUtcNow();
                claimed = await session.Platform.ClaimDeliveriesAsync(now, now + _options.Timeout + TimeSpan.FromSeconds(30), 20, cancellationToken).ConfigureAwait(false);
                webhooks = (await session.Platform.ListWebhooksAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(w => w.Id);
                // A document read with other rights than the webhook's reader's now goes without it: a delivery the
                // dispatcher inserted after a settings save withheld the queued ones (it read the webhook before the save).
                // The claimed rows are locked here, so a save's own withholding waits for this transaction.
                var withheld = new HashSet<Guid>();
                foreach (var delivery in claimed)
                {
                    if (webhooks.TryGetValue(delivery.WebhookId, out var webhook) && WebhookDocuments.ReadByAnother(delivery, webhook)
                        && await session.Platform.WithholdDeliveryDocumentsAsync(webhook.Id, delivery.Id, WebhookDocuments.CurrentReaderKey(webhook), cancellationToken).ConfigureAwait(false) > 0)
                    {
                        withheld.Add(delivery.Id);
                    }
                }
                if (withheld.Count > 0)
                {
                    var sent = new List<DeliveryRow>(claimed.Count);
                    foreach (var delivery in claimed)
                    {
                        sent.Add(withheld.Contains(delivery.Id) ? await session.Platform.GetDeliveryAsync(delivery.Id, cancellationToken).ConfigureAwait(false) ?? delivery : delivery);
                    }
                    claimed = sent;
                }
                if (_documents is not null)
                {
                    claimed = await _documents.AsReadNowAsync(session, webhooks, claimed, now, cancellationToken).ConfigureAwait(false);
                }
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (claimed.Count == 0)
            {
                return attempted;
            }
            await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken }, async (delivery, ct) =>
            {
                if (webhooks.TryGetValue(delivery.WebhookId, out var webhook))
                {
                    var outcome = await SendAsync(webhook, delivery, ct).ConfigureAwait(false);
                    await RecordAsync(webhook, delivery, outcome, ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            attempted += claimed.Count;
        }
        return attempted;
    }

    /// <summary>What one attempt got: the HTTP status (null when there was no response), the start of the response body, and the error.</summary>
    public sealed record Attempt(bool Success, int? Status, string? Response, string? Error);

    /// <summary>
    /// Posts one delivery, signed. Never throws for the receiver's failures; they are the attempt's outcome. A kept-alive
    /// connection that ends without a byte of an answer (closed by the receiver just as the request went out) isn't one yet: the
    /// message goes out once more, on a new connection and within the same timeout, and what that gets is the attempt's outcome.
    /// Nothing goes out while the webhook has a stored header whose value can't be sent, so no request lacks its authentication;
    /// a header whose name can't be sent never was, and is left out.
    /// </summary>
    public async Task<Attempt> SendAsync(WebhookRow webhook, DeliveryRow delivery, CancellationToken cancellationToken)
    {
        using var activity = WorkerTelemetry.ActivitySource.StartActivity("aronia webhook delivery");
        activity?.SetTag("aronia.webhook", webhook.Name);
        activity?.SetTag("aronia.webhook.type", delivery.Type);
        var payload = delivery.Payload;
        if (WebhookPayloads.HasProblemText(payload))
        {
            payload = (JsonObject)payload.DeepClone();
            WebhookPayloads.DropProblemText(payload);
        }
        var body = payload.ToJsonString();
        var (headers, leftOut, unsendable) = HeadersOf(webhook);
        var attempt = unsendable.Count > 0
            ? new Attempt(false, null, null, WebhookRules.Unsendable(unsendable))
            : await AttemptAsync(webhook, headers, delivery.MessageId, body, cancellationToken).ConfigureAwait(false);
        if (!attempt.Success && unsendable.Count == 0 && leftOut.Count > 0)
        {
            attempt = attempt with { Error = attempt.Error + WebhookRules.LeftOut(leftOut) };
        }
        WorkerTelemetry.WebhookDeliveries.Add(1, new KeyValuePair<string, object?>("outcome", attempt.Success ? "succeeded" : "failed"));
        if (!attempt.Success)
        {
            WorkerTelemetry.WebhookFailures.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, attempt.Error);
        }
        return attempt;
    }

    /// <summary>
    /// The webhook's own headers for a request, and the names of the stored ones a request can't carry: by their name, and by their
    /// value. Such a header was stored before either was checked; the first attempt that meets it logs a warning.
    /// </summary>
    private (List<KeyValuePair<string, string>> Headers, List<string> LeftOut, List<string> Unsendable) HeadersOf(WebhookRow webhook)
    {
        var headers = new List<KeyValuePair<string, string>>();
        var leftOut = new List<string>();
        var unsendable = new List<string>();
        foreach (var (name, value) in webhook.Headers)
        {
            if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
            {
                continue;
            }
            if (!WebhookRules.IsHeaderName(name))
            {
                leftOut.Add(name);
                if (_warned.TryAdd((webhook.Id, name), true))
                {
                    LogHeaderLeftOut(_logger, webhook.Name, WebhookRules.Shown(name));
                }
            }
            else if (!WebhookRules.IsHeaderValue(v.GetValue<string>()))
            {
                unsendable.Add(name);
                if (_warned.TryAdd((webhook.Id, name), true))
                {
                    LogHeaderUnsendable(_logger, webhook.Name, WebhookRules.Shown(name));
                }
            }
            else
            {
                headers.Add(new(name, v.GetValue<string>()));
            }
        }
        return (headers, leftOut, unsendable);
    }

    /// <summary>One attempt's exchange with the receiver, whose failures are its outcome.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure to deliver is recorded on the delivery.")]
    private async Task<Attempt> AttemptAsync(WebhookRow webhook, List<KeyValuePair<string, string>> headers, string messageId, string body, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_options.Timeout);
            using var response = await PostAsync(_http, webhook, headers, messageId, body, limit.Token).ConfigureAwait(false)
                ?? (await PostAsync(_newConnection, webhook, headers, messageId, body, limit.Token, last: true).ConfigureAwait(false))!;
            var text = await ReadCappedAsync(response, limit.Token, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return new Attempt(response.IsSuccessStatusCode, status, StoredText.Of(text), response.IsSuccessStatusCode ? null : $"HTTP {status}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new Attempt(false, null, null, ex is OperationCanceledException ? $"No response within {_options.Timeout.TotalSeconds:0} seconds." : StoredText.Of(ex.Message));
        }
    }

    /// <summary>Posts a message, signed now. Null when a kept-alive connection ended without any answer, unless this is the <paramref name="last"/> try, which throws.</summary>
    private async Task<HttpResponseMessage?> PostAsync(HttpClient client, WebhookRow webhook, List<KeyValuePair<string, string>> headers, string messageId, string body, CancellationToken cancellationToken, bool last = false)
    {
        var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, webhook.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        request.Headers.Remove("webhook-id");
        request.Headers.Add("webhook-id", messageId);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", WebhookSignature.Sign(webhook.Secret, messageId, timestamp, body));
        var exchange = WebhookExchange.Begin();
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException) when (!last && exchange.KeptAliveClosed && !cancellationToken.IsCancellationRequested)
        {
            Activity.Current?.AddEvent(new ActivityEvent("aronia.webhook.connection_closed"));
            return null;
        }
    }

    /// <summary>
    /// The start of a response's body, as far as it came before <paramref name="limit"/> (the attempt's timeout) or before the connection
    /// ended. The status is the receiver's answer and the body is only kept to show, so a body that never finishes fails nothing.
    /// </summary>
    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        var read = 0;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit).ConfigureAwait(false);
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), limit).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                read += n;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>Records an attempt on its delivery (and the webhook's failure count).</summary>
    public async Task RecordAsync(WebhookRow webhook, DeliveryRow delivery, Attempt attempt, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var dead = !attempt.Success && delivery.Attempts >= _options.MaxAttempts;
        var backoff = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, Math.Max(0, delivery.Attempts - 1)), 6 * 3600) * (0.9 + (Random.Shared.NextDouble() * 0.2)));
        await using var session = await _storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Platform.CompleteDeliveryAsync(delivery.Id, delivery.Attempts,
            attempt.Success ? DeliveryStates.Succeeded : dead ? DeliveryStates.Dead : DeliveryStates.Pending,
            attempt.Status, attempt.Response, attempt.Error, attempt.Success || dead ? now : now + backoff, attempt.Success ? now : null, cancellationToken).ConfigureAwait(false);
        var disabled = await session.Platform.RecordWebhookOutcomeAsync(webhook.Id, attempt.Success, _options.FailureThreshold, _options.FailurePeriod,
            WebhookRules.Disabled(_options.FailureThreshold, _options.FailurePeriod, attempt.Error), now, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (disabled)
        {
            LogDisabled(_logger, webhook.Name, _options.FailureThreshold);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _newConnection.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {Webhook} was disabled after {Threshold} or more failed attempts in a row over the failure period")]
    private static partial void LogDisabled(ILogger logger, string webhook, int threshold);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {Webhook} is sent without its header {Header}: a request can't carry a header with that name. Set the webhook's headers again")]
    private static partial void LogHeaderLeftOut(ILogger logger, string webhook, string header);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {Webhook} isn't sent: the stored value for its header {Header} has a control character or a character outside ASCII. Set the webhook's headers again")]
    private static partial void LogHeaderUnsendable(ILogger logger, string webhook, string header);
}

/// <summary>Keeps the webhooks from configuration (<c>Aronia:Webhooks:Endpoints</c>) in step with the table at startup.</summary>
public sealed class ConfiguredWebhookSync(IStorage storage, WebhookOptions options, TimeProvider clock, Operations.HostInfo? host = null, Query.QueryEngine? engine = null)
    : IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var existing = (await session.Platform.ListWebhooksAsync(cancellationToken).ConfigureAwait(false)).Where(w => w.Source == "config").ToDictionary(w => w.Name, StringComparer.Ordinal);
        foreach (var (name, configured) in options.Endpoints)
        {
            var url = WebhookRules.CheckUrl(configured.Url, options.AllowsPrivate(host?.Environment ?? "production"), $"Aronia:Webhooks:Endpoints:{name}:Url");
            if (!WebhookSignature.IsValidSecret(configured.Secret))
            {
                throw new InvalidOperationException($"Aronia: Aronia:Webhooks:Endpoints:{name}:Secret must be a secret like whsec_<base64 of at least 24 bytes>.");
            }
            var kind = configured.Kind is WebhookKinds.Revalidate ? WebhookKinds.Revalidate : configured.Kind is WebhookKinds.Events ? WebhookKinds.Events
                : throw new InvalidOperationException($"Aronia: Aronia:Webhooks:Endpoints:{name}:Kind is '{configured.Kind}'; use events or revalidate.");
            var events = kind == WebhookKinds.Revalidate ? (IReadOnlyList<string>)["*"] : configured.Events.Count > 0 ? configured.Events : ["*"];
            JsonObject? where;
            try
            {
                where = configured.Where is { Length: > 0 } text ? JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object") : null;
            }
            catch (JsonException e)
            {
                throw new InvalidOperationException($"Aronia: Aronia:Webhooks:Endpoints:{name}:Where isn't a JSON object ({e.Message}).", e);
            }
            var select = configured.Select is { Length: > 0 } s ? s : null;
            try
            {
                WebhookDocuments.Check(engine, kind, events, configured.Types, configured.Include, where, select, visibility: configured.Visibility);
            }
            catch (Problems.ProblemException problem)
            {
                throw new InvalidOperationException($"Aronia: Aronia:Webhooks:Endpoints:{name}: {problem.Message}", problem);
            }
            if (existing.Remove(name, out var row))
            {
                await session.Platform.UpdateWebhookAsync(row with
                {
                    Kind = kind,
                    Url = url,
                    Events = events,
                    Sites = configured.Sites,
                    Types = configured.Types,
                    Locales = configured.Locales,
                    Secret = configured.Secret,
                    UpdatedAt = now,
                    Include = configured.Include,
                    Where = where,
                    Select = select,
                    Visibility = configured.Visibility,
                    Reader = null,
                }, cancellationToken).ConfigureAwait(false);
            }
            else if (await session.Platform.GetWebhookByNameAsync(name, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new InvalidOperationException($"Aronia: the configured webhook '{name}' has the name of a webhook created through the API. Rename one of them.");
            }
            else
            {
                await session.Platform.InsertWebhookAsync(new WebhookRow(Guid.CreateVersion7(now), name, kind, "config", url, events, configured.Sites, configured.Types,
                    configured.Locales, [], configured.Secret, true, 0, null, now, null, now)
                {
                    Include = configured.Include,
                    Where = where,
                    Select = select,
                    Visibility = configured.Visibility,
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (var gone in existing.Values)
        {
            await session.Platform.DeleteWebhookAsync(gone.Id, cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The rules a webhook's URL follows, wherever it comes from.</summary>
public static partial class WebhookRules
{
    /// <summary>
    /// Whether a request can carry a header with this name: .NET keeps some for the content (<c>Allow</c>, <c>Expires</c>,
    /// <c>Content-Language</c>) and leaves them out of a request without a word.
    /// </summary>
    public static bool IsHeaderName(string name)
    {
        using var request = new HttpRequestMessage();
        return request.Headers.TryAddWithoutValidation(name, "x");
    }

    /// <summary>
    /// A delivery's error when nothing was sent over a stored header's value. Like the note of <see cref="LeftOut"/> it names
    /// headers, never a value.
    /// </summary>
    internal static string Unsendable(IEnumerable<string> names) =>
        $"Not sent: the webhook's stored value for {Quoted(names)} has a control character or a character outside ASCII, which a header can't carry. Set the webhook's headers again.";

    /// <summary>Whether a delivery's error is <see cref="Unsendable"/>'s, whole: the core's own text, not an exception's.</summary>
    internal static bool IsUnsendable(string error) => UnsendableText().IsMatch(error);

    /// <summary>What a failed delivery's error says after the error itself when stored headers were left out.</summary>
    internal static string LeftOut(IEnumerable<string> names) => $" (sent without {Quoted(names)}: a request can't carry a header with that name)";

    /// <summary>Why a webhook is disabled after repeated failures, with the last attempt's error.</summary>
    internal static string Disabled(int threshold, TimeSpan period, string? error) =>
        $"Disabled after {threshold} or more failed attempts in a row over at least {period} (the last: {error}).";

    /// <summary>
    /// A webhook's stored reason with <paramref name="instead"/> for an error that isn't certainly the core's own text (a status, the
    /// names of headers left out, or <see cref="Unsendable"/>'s). Only the reason of <see cref="Disabled"/>, in an earlier version's
    /// words too, holds an error; the others are the core's own.
    /// </summary>
    internal static string WithOwnErrorOnly(string reason, string instead)
    {
        if (!reason.StartsWith("Disabled after ", StringComparison.Ordinal))
        {
            return reason;
        }
        if (DisabledText().Match(reason) is not { Success: true } match)
        {
            return instead;
        }
        var error = match.Groups["error"];
        return StatusText().IsMatch(error.Value) || IsUnsendable(error.Value) ? reason : $"{reason[..error.Index]}{instead}{reason[(error.Index + error.Length)..]}";
    }

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{Shown(n)}'"));

    /// <summary>A stored header's name as errors and logs show it. One stored before names were checked to the end may end with a newline.</summary>
    internal static string Shown(string name) => string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '?'));

    [System.Text.RegularExpressions.GeneratedRegex(@"^Not sent: the webhook's stored value for '[A-Za-z0-9?-]+'(?:, '[A-Za-z0-9?-]+')* has a control character or a character outside ASCII, which a header can't carry\. Set the webhook's headers again\.\z")]
    private static partial System.Text.RegularExpressions.Regex UnsendableText();

    [System.Text.RegularExpressions.GeneratedRegex(@"^HTTP [0-9]{3}(?: \(sent without '[A-Za-z0-9?-]+'(?:, '[A-Za-z0-9?-]+')*: a request can't carry a header with that name\))?\z")]
    private static partial System.Text.RegularExpressions.Regex StatusText();

    [System.Text.RegularExpressions.GeneratedRegex(@"^Disabled after [0-9]+ (?:or more )?failed attempts in a row(?: over at least [0-9.:]+)? \(the last: (?<error>.*)\)\.\z",
        System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex DisabledText();

    /// <summary>
    /// Whether a header can carry <paramref name="value"/>: printable ASCII and tabs. The HTTP client writes a line break or
    /// another control character as it is, and refuses the whole request over a character outside ASCII.
    /// </summary>
    public static bool IsHeaderValue(string value) => value.All(c => c is '\t' or (>= ' ' and <= '~'));

    /// <summary>
    /// An absolute http(s) URL without credentials; http and private or loopback literal addresses only where private
    /// targets are allowed (the connect-time check in <see cref="SafeHttp"/> covers names that resolve to them).
    /// </summary>
    public static string CheckUrl(string url, bool allowPrivate, string what)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
        {
            throw Problems.Fail.Usage(Problems.UsageReason.UnsafeUrl, $"{what} '{url}' isn't an absolute http or https URL (without credentials or a fragment).",
                "Use a URL like https://www.example.com/__aronia/revalidate.");
        }
        if (!allowPrivate && uri.Scheme != "https")
        {
            throw Problems.Fail.Usage(Problems.UsageReason.UnsafeUrl, $"{what} must use https outside development.", "Use the receiver's https URL.");
        }
        if (!allowPrivate && (uri.IsLoopback || (System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && !SafeHttp.IsPublic(address))))
        {
            throw Problems.Fail.Usage(Problems.UsageReason.UnsafeUrl, $"{what} points to a private or loopback address, which webhooks may not reach here.",
                "Use a public address, or allow private targets (Aronia:Webhooks:AllowPrivateTargets) where that is safe.");
        }
        return uri.AbsoluteUri;
    }
}
