using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Webhooks;

[Operation("webhooks.create", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "Register a webhook: a URL, the event types it gets (events kind; entry.* and * match by prefix) or kind revalidate (the cache tags of each publish), optional site, type and locale filters and headers. Deliveries are signed with its secret (Standard Webhooks); a secret is generated when none is given and returned once.")]
[HttpEndpoint("POST", "webhooks", SuccessStatus = 201)]
[OperationExample("Revalidate the front end on publish", """{ "name": "front-end", "url": "https://www.example.com/__aronia/revalidate", "kind": "revalidate" }""")]
[OperationExample("Published articles to a search service", """{ "name": "search", "url": "https://search.example.com/hooks/aronia", "events": ["entry.published", "entry.unpublished"], "types": ["article"] }""")]
[OperationExample("Published articles with their documents", """{ "name": "article-feed", "url": "https://search.example.com/hooks/articles", "events": ["entry.published"], "types": ["article"], "include": "document", "where": { "title": { "neq": "" } }, "select": "title,summary" }""")]
[OperationExample("A public search index's feed", """{ "name": "public-index", "url": "https://search.example.com/hooks/public", "events": ["entry.published", "entry.unpublished", "entry.visibilityChanged"], "include": "document", "visibility": "public" }""")]
[OperationReasons(UsageReason.UnsafeUrl, UsageReason.BadInput, ConflictReason.ConcurrentChange, UsageReason.UnknownType, UsageReason.NotFilterable, UsageReason.TooComplex, UsageReason.NotSupported, UsageReason.BadSelect, UsageReason.FieldHidden)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWebhook : IOperation<WebhookCreated>
{
    public required string Name { get; init; }

    public required string Url { get; init; }

    /// <summary><c>events</c> (default) or <c>revalidate</c>.</summary>
    public string? Kind { get; init; }

    /// <summary>The event types an <c>events</c> webhook gets (required for that kind).</summary>
    public IReadOnlyList<string>? Events { get; init; }

    public IReadOnlyList<string>? Sites { get; init; }

    public IReadOnlyList<string>? Types { get; init; }

    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Extra request headers (an API key the receiver wants, say).</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>The signing secret, <c>whsec_</c> and base64 of at least 24 bytes. Generated when absent.</summary>
    public string? Secret { get; init; }

    /// <summary>
    /// <c>document</c>: each delivery carries the document its event is about, read when it is dispatched with your rights
    /// (an events webhook whose events are all entry events; events.types lists each type's document source).
    /// </summary>
    public string? Include { get; init; }

    /// <summary>The Query API's where (JSON form): only events whose document matches are delivered. Needs include.</summary>
    public JsonObject? Where { get; init; }

    /// <summary>The Query API's select: the fields of the document's body. Needs include.</summary>
    public string? Select { get; init; }

    /// <summary>
    /// <c>public</c>: deliver what the public may read (M20-B): a restricted entry's events go out with ids only
    /// (<c>documentWithheld</c>), and fields with a visibility are left out of the bodies. Needs include.
    /// </summary>
    public string? Visibility { get; init; }
}

[Operation("webhooks.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "List the webhooks (from the API and from configuration), with whether each is enabled and why one was disabled. Secrets are never returned.")]
[HttpEndpoint("GET", "webhooks")]
[OperationExample("Every webhook", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListWebhooks : IOperation<WebhookList>;

[Operation("webhooks.get", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage], Summary = "Read a webhook: its kind, URL, events, filters, whether it is enabled and its failure count.")]
[HttpEndpoint("GET", "webhooks/{webhook}")]
[OperationExample("A webhook", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Webhook)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetWebhook : IOperation<WebhookView>
{
    public required Guid Webhook { get; init; }
}

[Operation("webhooks.update", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage], Idempotent = true,
    Summary = "Change a webhook: its URL, events, filters, headers or secret, or enable it again (which resets its failure count). Webhooks from configuration are changed there.")]
[HttpEndpoint("PATCH", "webhooks/{webhook}")]
[OperationExample("Enable a disabled webhook", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "enabled": true }""")]
[OperationExample("Carry drafts of one type", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "events": ["entry.draftSaved"], "types": ["article"], "include": "document", "select": "title" }""")]
[OperationReasons(NotFoundReason.Webhook, RefusedReason.ConfiguredInCode, UsageReason.UnsafeUrl, UsageReason.BadInput, UsageReason.UnknownType, UsageReason.NotFilterable, UsageReason.TooComplex, UsageReason.NotSupported, UsageReason.BadSelect, UsageReason.FieldHidden)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateWebhook : IOperation<WebhookView>
{
    public required Guid Webhook { get; init; }

    public string? Url { get; init; }

    public IReadOnlyList<string>? Events { get; init; }

    public IReadOnlyList<string>? Sites { get; init; }

    public IReadOnlyList<string>? Types { get; init; }

    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Replaces the webhook's headers; <c>{}</c> removes them. Needed when a webhook with headers gets a URL on another server (scheme, host or port).</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public string? Secret { get; init; }

    public bool? Enabled { get; init; }

    /// <summary><c>document</c> to carry documents (read with your rights from now on), <c>none</c> to stop (which drops where and select too).</summary>
    public string? Include { get; init; }

    /// <summary>The Query API's where (JSON form); <c>{}</c> removes it.</summary>
    public JsonObject? Where { get; init; }

    /// <summary>The Query API's select; an empty string removes it.</summary>
    public string? Select { get; init; }

    /// <summary><c>public</c> to deliver only what the public may read (needs include); an empty string removes it.</summary>
    public string? Visibility { get; init; }
}

[Operation("webhooks.delete", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage], Idempotent = true,
    Summary = "Remove a webhook and its deliveries. Webhooks from configuration are removed there.")]
[HttpEndpoint("POST", "webhooks/{webhook}/delete")]
[OperationExample("Remove a webhook", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Webhook, RefusedReason.ConfiguredInCode)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteWebhook : IOperation<WebhookDeleted>
{
    public required Guid Webhook { get; init; }
}

[Operation("webhooks.test", Effect = Effect.External, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "Send a signed webhook.test message to a webhook now and return the delivery with the receiver's response (aronia webhooks test).")]
[HttpEndpoint("POST", "webhooks/{webhook}/test")]
[OperationExample("Ping a webhook", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Webhook)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TestWebhook : IOperation<DeliveryView>
{
    public required Guid Webhook { get; init; }
}

[Operation("webhooks.deliveries", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "List a webhook's deliveries, newest first: each message's state (pending, sending, succeeded, dead), attempts, and the last response or error. Kept 30 days.")]
[HttpEndpoint("GET", "webhooks/{webhook}/deliveries")]
[OperationExample("Recent deliveries", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Webhook)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListDeliveries : IOperation<DeliveryList>
{
    public required Guid Webhook { get; init; }

    /// <summary>At most this many (default 50, at most 200).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>Include each delivery's payload.</summary>
    public bool Payloads { get; init; }
}

[Operation("webhooks.redeliver", Effect = Effect.External, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "Send a delivery again (a dead one too) with the same message id, so the receiver can tell it is the same message.")]
[HttpEndpoint("POST", "webhooks/deliveries/{delivery}/redeliver")]
[OperationExample("Replay a delivery", """{ "delivery": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Delivery)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RedeliverWebhook : IOperation<DeliveryView>, IExternalHandlerWritesOnly
{
    public required Guid Delivery { get; init; }
}

/// <summary>A webhook as the API shows it (no secret).</summary>
public sealed record WebhookView(
    Guid Id,
    string Name,
    string Kind,
    string Source,
    string Url,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> Sites,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> Locales,
    IReadOnlyList<string> Headers,
    bool Enabled,
    int Failures,
    string? DisabledReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary><c>document</c> when deliveries carry documents.</summary>
    public string? Include { get; init; }

    public JsonObject? Where { get; init; }

    public string? Select { get; init; }

    /// <summary><c>public</c> when deliveries carry only what the public may read (M20-B).</summary>
    public string? Visibility { get; init; }

    /// <summary>Whose rights read the documents (null: the system, for a webhook from configuration).</summary>
    public ActorRef? Reader { get; init; }

    /// <summary>Why recent deliveries went out without their documents (<c>documentWithheld</c>), until documents are read again.</summary>
    public string? DocumentWarning { get; init; }

    public DateTimeOffset? DocumentWarningAt { get; init; }

    /// <summary>When its current run of failed attempts began; null while its last attempt succeeded.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    public static WebhookView From(WebhookRow w) => new(w.Id, w.Name, w.Kind, w.Source, w.Url, w.Events, w.Sites, w.Types, w.Locales, [.. w.Headers.Select(h => h.Key)],
        w.Enabled, w.Failures, w.DisabledReason, w.CreatedAt, w.UpdatedAt)
    {
        Include = w.Include,
        Where = (JsonObject?)w.Where?.DeepClone(),
        Select = w.Select,
        Visibility = w.Visibility,
        Reader = w.Include is null ? null : w.Reader?.ToRef(),
        DocumentWarning = w.Include is null ? null : w.DocumentWarning,
        DocumentWarningAt = w.Include is null ? null : w.DocumentWarningAt,
        FailingSince = w.FailingSince,
    };
}

/// <summary>A created webhook with its secret, returned this once (a retry with the same idempotency key answers without it).</summary>
public sealed record WebhookCreated(WebhookView Webhook, string? Secret) : ICreatedResult, IShownOnceResult
{
    public object WithoutSecret() => this with { Secret = null };

    string ICreatedResult.ResourcePath => $"webhooks/{Webhook.Id}";
}

public sealed record WebhookList(IReadOnlyList<WebhookView> Items);

public sealed record WebhookDeleted(Guid Id, bool Deleted);

/// <summary>A delivery: its message id (the <c>webhook-id</c> header), type, state, attempts, the last response and when it is tried next.</summary>
public sealed record DeliveryView(
    Guid Id,
    Guid Webhook,
    string MessageId,
    Guid? EventId,
    string Type,
    string State,
    int Attempts,
    int? LastStatus,
    string? LastResponse,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    JsonObject? Payload)
{
    public static DeliveryView From(DeliveryRow d, bool payload) => new(d.Id, d.WebhookId, d.MessageId, d.EventId, d.Type, d.State, d.Attempts, d.LastStatus,
        d.LastResponse, d.LastError, d.CreatedAt, d.NextAttemptAt, d.DeliveredAt, payload ? (JsonObject)d.Payload.DeepClone() : null);
}

public sealed record DeliveryList(IReadOnlyList<DeliveryView> Items);

internal static partial class WebhookHandlers
{
    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex HeaderName();

    public static string State(WebhookRow webhook)
    {
        var headers = string.Join("\u001f", webhook.Headers.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Key + "=" + (p.Value?.ToJsonString() ?? "null")));
        return string.Join("\n",
            webhook.Name, webhook.Kind, webhook.Source, webhook.Url, webhook.Secret, headers,
            string.Join(",", webhook.Events), string.Join(",", webhook.Sites), string.Join(",", webhook.Types), string.Join(",", webhook.Locales),
            webhook.Enabled ? "enabled" : "disabled", webhook.Include ?? "", webhook.Where?.ToJsonString() ?? "", webhook.Select ?? "", webhook.Visibility ?? "",
            webhook.Reader is null ? "" : System.Text.Json.JsonSerializer.Serialize(webhook.Reader, Json.AroniaJson.Context.Actor));
    }

    public static void Observe(OperationContext ctx, WebhookRow webhook) => ctx.Observe($"webhook:{webhook.Id}", State(webhook));

    public static void Observe(OperationContext ctx, DeliveryRow delivery) =>
        ctx.Observe($"delivery:{delivery.Id}", string.Join("\n",
            delivery.WebhookId, delivery.MessageId, delivery.EventId?.ToString() ?? "", delivery.Type, delivery.State,
            delivery.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            delivery.NextAttemptAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            delivery.LeaseUntil?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            delivery.LastStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", delivery.LastResponse ?? "", delivery.LastError ?? "",
            delivery.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            delivery.DeliveredAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "", delivery.Reader ?? ""));

    public static async ValueTask<WebhookRow> FindAsync(OperationContext ctx, Guid id, CancellationToken ct) =>
        await ctx.Platform.GetWebhookAsync(id, ct).ConfigureAwait(false)
            ?? throw Fail.NotFound(NotFoundReason.Webhook, $"There is no webhook {id}.", "List the webhooks with webhooks.list.");

    public static void CheckEvents(IReadOnlyList<string> events)
    {
        foreach (var e in events)
        {
            if (!Events.EventPatterns.IsPattern(e))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{e}' isn't an event type (entry.published), a prefix (entry.*) or *.", errors: [new ProblemError("/events", "badInput", e)]);
            }
        }
    }

    public static JsonObject Headers(IReadOnlyDictionary<string, string>? headers)
    {
        var result = new JsonObject();
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (name.StartsWith("webhook-", StringComparison.OrdinalIgnoreCase) || name.Equals("content-type", StringComparison.OrdinalIgnoreCase)
                || !HeaderName().IsMatch(name))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' can't be a webhook header (webhook-* and Content-Type are set by Aronia).", errors: [new ProblemError("/headers", "badInput", name)]);
            }
            if (!WebhookRules.IsHeaderName(name))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' can't be a webhook header: it describes a message's content, and a request can't carry it as a header of its own.",
                    "Use another name, such as X-Api-Key.", [new ProblemError("/headers", "badInput", name)]);
            }
            if (value is not null && !WebhookRules.IsHeaderValue(value))
            {
                // The value may be a secret, so the problem names the header only.
                throw Fail.Usage(UsageReason.BadInput, $"The value of the webhook header '{name}' has a line break, another control character or a character outside ASCII, which can't be sent.",
                    "Send the value on one line, in ASCII (a tab is allowed).", [new ProblemError($"/headers/{name}", "badInput", "malformed")]);
            }
            result[name] = value;
        }
        return result;
    }

    public static string Secret(string? secret) =>
        secret is null ? WebhookSignature.NewSecret()
        : WebhookSignature.IsValidSecret(secret) ? secret
        : throw Fail.Usage(UsageReason.BadInput, "A webhook secret is whsec_ followed by base64 of at least 24 bytes.", "Leave it out to have one generated.", [new ProblemError("/secret", "badInput", "malformed")]);

    public static void Configurable(WebhookRow webhook)
    {
        if (webhook.Source == "config")
        {
            throw Fail.Refused(RefusedReason.ConfiguredInCode, $"The webhook '{webhook.Name}' comes from configuration (Aronia:Webhooks:Endpoints:{webhook.Name}).",
                "Change or remove it in the host's configuration.");
        }
    }
}

internal sealed class CreateWebhookHandler(WebhookOptions options, HostInfo? host = null, Query.QueryEngine? engine = null, Events.EventCatalog? eventCatalog = null) : IOperationHandler<CreateWebhook, WebhookCreated>
{
    public async ValueTask<WebhookCreated> Handle(CreateWebhook op, OperationContext ctx, CancellationToken ct)
    {
        var catalog = eventCatalog ?? Events.EventCatalog.Core;
        var kind = op.Kind ?? WebhookKinds.Events;
        if (kind is not (WebhookKinds.Events or WebhookKinds.Revalidate))
        {
            throw Fail.Usage(UsageReason.BadInput, $"A webhook's kind is events or revalidate, not '{kind}'.", errors: [new ProblemError("/kind", "badInput", kind)]);
        }
        if (string.IsNullOrWhiteSpace(op.Name) || op.Name.Length > 100)
        {
            throw Fail.Usage(UsageReason.BadInput, "A webhook needs a name of at most 100 characters.", errors: [new ProblemError("/name", "badInput", "empty or too long")]);
        }
        var events = kind == WebhookKinds.Revalidate ? (IReadOnlyList<string>)["*"] : op.Events is { Count: > 0 } e ? e
            : throw Fail.Usage(UsageReason.BadInput, "An events webhook needs the event types it gets (events: [\"entry.published\"], or [\"*\"]).", errors: [new ProblemError("/events", "required", "missing")]);
        WebhookHandlers.CheckEvents(events);
        var url = WebhookRules.CheckUrl(op.Url, options.AllowsPrivate(host?.Environment ?? "production"), "The webhook URL");
        if (await ctx.Platform.GetWebhookByNameAsync(op.Name, ct).ConfigureAwait(false) is not null)
        {
            throw Fail.Conflict(ConflictReason.ConcurrentChange, $"A webhook named '{op.Name}' exists.", "Pick another name, or update that webhook.");
        }
        WebhookDocuments.Check(engine, kind, events, op.Types ?? [], op.Include, op.Where, op.Select, visibility: op.Visibility, catalog: catalog);
        var secret = WebhookHandlers.Secret(op.Secret);
        var row = new WebhookRow(ctx.NewId(), op.Name, kind, "api", url, events, op.Sites ?? [], op.Types ?? [], op.Locales ?? [], WebhookHandlers.Headers(op.Headers),
            secret, true, 0, null, ctx.Now, ctx.Actor.ToRef(), ctx.Now)
        {
            Include = op.Include,
            Where = op.Where,
            Select = op.Select,
            Visibility = op.Visibility,
            Reader = op.Include is null ? null : ctx.Actor,
        };
        await ctx.Platform.InsertWebhookAsync(row, ct).ConfigureAwait(false);
        return new WebhookCreated(WebhookView.From(row), secret);
    }
}

internal sealed class ListWebhooksHandler : IOperationHandler<ListWebhooks, WebhookList>
{
    public async ValueTask<WebhookList> Handle(ListWebhooks op, OperationContext ctx, CancellationToken ct) =>
        new([.. (await ctx.Platform.ListWebhooksAsync(ct).ConfigureAwait(false)).Select(WebhookView.From)]);
}

internal sealed class GetWebhookHandler : IOperationHandler<GetWebhook, WebhookView>
{
    public async ValueTask<WebhookView> Handle(GetWebhook op, OperationContext ctx, CancellationToken ct) =>
        WebhookView.From(await WebhookHandlers.FindAsync(ctx, op.Webhook, ct).ConfigureAwait(false));
}

internal sealed class UpdateWebhookHandler(WebhookOptions options, HostInfo? host = null, Query.QueryEngine? engine = null, Events.EventCatalog? eventCatalog = null) : IOperationHandler<UpdateWebhook, WebhookView>
{
    public async ValueTask<WebhookView> Handle(UpdateWebhook op, OperationContext ctx, CancellationToken ct)
    {
        var catalog = eventCatalog ?? Events.EventCatalog.Core;
        var row = await WebhookHandlers.FindAsync(ctx, op.Webhook, ct).ConfigureAwait(false);
        var enabling = op.Enabled == true && !row.Enabled;
        // Enabling again is allowed for configured webhooks too (it is how a disabled one comes back); nothing else is.
        var settings = op.Url is not null || op.Events is not null || op.Sites is not null || op.Types is not null || op.Locales is not null || op.Headers is not null
            || op.Secret is not null || op.Include is not null || op.Where is not null || op.Select is not null || op.Visibility is not null;
        if (settings || op.Enabled == false)
        {
            WebhookHandlers.Configurable(row);
        }
        if (op.Events is { } events)
        {
            if (row.Kind == WebhookKinds.Revalidate)
            {
                throw Fail.Usage(UsageReason.BadInput, "A revalidate webhook gets every publish's cache tags; it has no event list.");
            }
            WebhookHandlers.CheckEvents(events);
        }
        var updated = row with
        {
            Url = op.Url is { } url ? WebhookRules.CheckUrl(url, options.AllowsPrivate(host?.Environment ?? "production"), "The webhook URL") : row.Url,
            Events = op.Events ?? row.Events,
            Sites = op.Sites ?? row.Sites,
            Types = op.Types ?? row.Types,
            Locales = op.Locales ?? row.Locales,
            Headers = op.Headers is null ? row.Headers : WebhookHandlers.Headers(op.Headers),
            Secret = op.Secret is null ? row.Secret : WebhookHandlers.Secret(op.Secret),
            Enabled = op.Enabled ?? row.Enabled,
            Failures = enabling ? 0 : row.Failures,
            DisabledReason = enabling ? null : op.Enabled == false ? "Disabled through the API." : row.DisabledReason,
            UpdatedAt = ctx.Now,
        };
        if (op.Headers is null && row.Headers.Count > 0
            && Uri.Compare(new Uri(row.Url), new Uri(updated.Url), UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            // Their values are write-only and may be secrets of the receiver they were given for.
            throw Fail.Usage(UsageReason.BadInput,
                $"The webhook's headers ({string.Join(", ", row.Headers.Select(h => h.Key))}) were given for {new Uri(row.Url).GetLeftPart(UriPartial.Authority)}, and the new URL is on another server.",
                "Send headers again with the values the new receiver takes, or headers: {} for none.", [new ProblemError("/headers", "badInput", "needed with the new URL")]);
        }
        var include = op.Include switch
        {
            null => row.Include,
            "none" => null,
            _ => op.Include,
        };
        updated = updated with
        {
            Include = include,
            Where = include is null ? null : op.Where is { Count: 0 } ? null : op.Where ?? row.Where,
            Select = include is null ? null : op.Select is "" ? null : op.Select ?? row.Select,
            Visibility = include is null ? null : op.Visibility is "" ? null : op.Visibility ?? row.Visibility,
        };
        if (op.Include is "none" && (op.Where is { Count: > 0 } || op.Select is { Length: > 0 } || op.Visibility is { Length: > 0 }))
        {
            throw Fail.Usage(UsageReason.BadInput, "include: none stops carrying documents, so it takes no where or select.", errors: [new ProblemError("/include", "badInput", "none")]);
        }
        if (include is null && op.Include is not "none" && (op.Where is { Count: > 0 } || op.Select is { Length: > 0 } || op.Visibility is { Length: > 0 }))
        {
            throw Fail.Usage(UsageReason.BadInput, "where and select filter and shape the document a delivery carries, so they need include: \"document\".",
                "Send include: \"document\" with them.", [new ProblemError(op.Where is { Count: > 0 } ? "/where" : "/select", "badInput", "needs include")]);
        }
        if (settings)
        {
            WebhookDocuments.Check(engine, updated.Kind, updated.Events, updated.Types, updated.Include, updated.Where, updated.Select, visibility: updated.Visibility, catalog: catalog);
            // Whoever saves a webhook's settings is whose rights read its documents from now on: a change of URL or filter
            // never sends documents with someone else's rights (enabling it again alone changes nothing).
            updated = updated with { Reader = updated.Include is null ? null : ctx.Actor, DocumentWarning = null, DocumentWarningAt = null };
        }
        await ctx.Platform.UpdateWebhookAsync(updated, ct).ConfigureAwait(false);
        if (settings)
        {
            // Documents its undelivered deliveries hold were read with the previous reader's rights: they go without them.
            await ctx.Platform.WithholdDeliveryDocumentsAsync(updated.Id, null, WebhookDocuments.CurrentReaderKey(updated), ct).ConfigureAwait(false);
        }
        return WebhookView.From(updated);
    }
}

internal sealed class DeleteWebhookHandler : IOperationHandler<DeleteWebhook, WebhookDeleted>
{
    public async ValueTask<WebhookDeleted> Handle(DeleteWebhook op, OperationContext ctx, CancellationToken ct)
    {
        if (await ctx.Platform.GetWebhookAsync(op.Webhook, ct).ConfigureAwait(false) is not { } row)
        {
            return new WebhookDeleted(op.Webhook, false);
        }
        WebhookHandlers.Configurable(row);
        return new WebhookDeleted(op.Webhook, await ctx.Platform.DeleteWebhookAsync(op.Webhook, ct).ConfigureAwait(false));
    }
}

internal sealed record PreparedWebhookTest(DeliveryRow Delivery, WebhookSender.Attempt Attempt);

/// <summary>
/// Sends a test webhook's message before its transaction opens (<see cref="IOperationPreparer"/>): the receiver may take
/// the webhook timeout, and no connection or lock is held while it answers. A dry run sends nothing.
/// </summary>
internal sealed class TestWebhookPreparer(WebhookSender sender, Hosting.EnvironmentState? environment = null) : IOperationPreparer
{
    public string Operation => "webhooks.test";

    public async ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken)
    {
        var operation = (TestWebhook)input;
        if (environment is not null)
        {
            await environment.EnsureOutboundAsync("sending a test webhook", cancellationToken).ConfigureAwait(false);
        }
        if (context.DryRun)
        {
            return null;
        }
        WebhookRow webhook;
        await using (var read = await context.Storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            webhook = await read.Platform.GetWebhookAsync(operation.Webhook, cancellationToken).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Webhook, $"There is no webhook {operation.Webhook}.", "List the webhooks with webhooks.list.");
        }
        if (context.ConfirmStateHash is { } expected &&
            OperationContext.StateHashOf(new Dictionary<string, string>(StringComparer.Ordinal) { [$"webhook:{webhook.Id}"] = WebhookHandlers.State(webhook) }) != expected)
        {
            throw Fail.Conflict(ConflictReason.ApprovalStale,
                "What the dry run of 'webhooks.test' showed has changed since it issued the confirm token.",
                "Run the dry run again, review what it shows now, and confirm with its new token.");
        }
        var now = context.Clock.GetUtcNow();
        var at = now.AddTicks(-(now.Ticks % 10));
        var payload = new JsonObject
        {
            ["type"] = WebhookKinds.TestType,
            ["timestamp"] = Serialization.FieldJson.FormatInstant(at),
            ["data"] = new JsonObject { ["webhook"] = webhook.Id.ToString(), ["name"] = webhook.Name },
        };
        var delivery = WebhookDispatcher.NewDelivery(webhook, $"msg_{Guid.CreateVersion7(at):N}", null, WebhookKinds.TestType, payload, at);
        var attempt = await sender.SendAsync(webhook, delivery, cancellationToken).ConfigureAwait(false);
        return new PreparedWebhookTest(delivery, attempt);
    }
}

internal sealed class TestWebhookHandler : IOperationHandler<TestWebhook, DeliveryView>
{
    public async ValueTask<DeliveryView> Handle(TestWebhook op, OperationContext ctx, CancellationToken ct)
    {
        var webhook = await WebhookHandlers.FindAsync(ctx, op.Webhook, ct).ConfigureAwait(false);
        WebhookHandlers.Observe(ctx, webhook);
        if (ctx.DryRun)
        {
            var payload = new JsonObject
            {
                ["type"] = WebhookKinds.TestType,
                ["timestamp"] = Serialization.FieldJson.FormatInstant(ctx.Now),
                ["data"] = new JsonObject { ["webhook"] = webhook.Id.ToString(), ["name"] = webhook.Name },
            };
            var dry = WebhookDispatcher.NewDelivery(webhook, $"msg_{ctx.NewId():N}", null, WebhookKinds.TestType, payload, ctx.Now);
            return DeliveryView.From(dry, payload: true);
        }
        if (ctx.Prepared is not PreparedWebhookTest prepared)
        {
            throw new InvalidOperationException("webhooks.test ran without its preparation step (TestWebhookPreparer), which sends before the transaction opens.");
        }
        var attempt = prepared.Attempt;
        var recorded = prepared.Delivery with
        {
            State = attempt.Success ? DeliveryStates.Succeeded : DeliveryStates.Dead,
            Attempts = 1,
            LastStatus = attempt.Status,
            LastResponse = attempt.Response,
            LastError = attempt.Error,
            DeliveredAt = attempt.Success ? ctx.Now : null,
        };
        await ctx.Platform.InsertDeliveriesAsync([recorded], ct).ConfigureAwait(false);
        return DeliveryView.From(recorded, payload: true);
    }
}

internal sealed class ListDeliveriesHandler(Events.EventCatalog? eventCatalog = null) : IOperationHandler<ListDeliveries, DeliveryList>
{
    public async ValueTask<DeliveryList> Handle(ListDeliveries op, OperationContext ctx, CancellationToken ct)
    {
        var catalog = eventCatalog ?? Events.EventCatalog.Core;
        await WebhookHandlers.FindAsync(ctx, op.Webhook, ct).ConfigureAwait(false);
        var rows = await ctx.Platform.ListDeliveriesAsync(op.Webhook, Math.Clamp(op.Limit ?? 50, 1, 200), ct).ConfigureAwait(false);
        // A stored document was read with its webhook's reader's rights: the list shows it only as the caller may read it.
        var ids = new HashSet<Guid>();
        if (op.Payloads && ctx.Actor.ReadableSites is not null)
        {
            foreach (var row in rows)
            {
                WebhookDocuments.EntriesOf(row.Payload, row.Type, ids, catalog);
            }
        }
        var heads = ids.Count > 0 ? await ctx.Content.GetEntryHeadsAsync(ids, ct).ConfigureAwait(false) : new Dictionary<Guid, EntryHead>();
        if (op.Payloads)
        {
            await Operations.Comments.CommentRules.HideUnseenAsync(ctx, rows.Select(r => (r.Type, r.Payload["data"]?["payload"] as JsonObject)), ct).ConfigureAwait(false);
        }
        return new DeliveryList([.. rows.Select(d => DeliveryView.From(d, op.Payloads) with
        {
            Payload = op.Payloads ? WebhookDocuments.ForViewer(d.Payload, ctx.View, ctx.Actor, d.Type, heads, catalog) : null,
        })]);
    }
}

internal sealed class RedeliverWebhookHandler : IOperationHandler<RedeliverWebhook, DeliveryView>
{
    public async ValueTask<DeliveryView> Handle(RedeliverWebhook op, OperationContext ctx, CancellationToken ct)
    {
        var delivery = await ctx.Platform.GetDeliveryAsync(op.Delivery, ct).ConfigureAwait(false)
            ?? throw Fail.NotFound(NotFoundReason.Delivery, $"There is no delivery {op.Delivery}.", "List a webhook's deliveries with webhooks.deliveries.");
        WebhookHandlers.Observe(ctx, delivery);
        // Sent again to the webhook as it is now: a document read with the rights of someone other than its reader now
        // (who may have moved the URL) goes without it.
        if (await ctx.Platform.GetWebhookAsync(delivery.WebhookId, ct).ConfigureAwait(false) is { } webhook)
        {
            WebhookHandlers.Observe(ctx, webhook);
            await ctx.Platform.WithholdDeliveryDocumentsAsync(webhook.Id, delivery.Id, WebhookDocuments.CurrentReaderKey(webhook), ct).ConfigureAwait(false);
        }
        else
        {
            ctx.Observe($"webhook:{delivery.WebhookId}", "missing");
        }
        await ctx.Platform.RequeueDeliveryAsync(op.Delivery, ctx.Now, ct).ConfigureAwait(false);
        return DeliveryView.From(await ctx.Platform.GetDeliveryAsync(op.Delivery, ct).ConfigureAwait(false) ?? delivery, payload: false);
    }
}
