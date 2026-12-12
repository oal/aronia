using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Webhooks;

/// <summary>
/// Documents in webhook deliveries (docs/spec/10-platform.md#documents-in-deliveries-m18-b): the rules a webhook's
/// <c>include</c>, <c>where</c> and <c>select</c> follow when it is saved, and the dispatcher's reading of the documents
/// its deliveries carry. Documents are read at dispatch, in bulk: one read per webhook, source, layer, site and locale in
/// a batch of events, never one per event.
/// </summary>
public static class WebhookDocuments
{
    /// <summary>The one value <c>include</c> takes.</summary>
    public const string Document = "document";

    /// <summary>The reason a delivery carries no document though its event's type has one: its reader may not read it.</summary>
    public const string Withheld = "documentWithheld";

    /// <summary>The reason a delivery carries no document though its event's type has one: there is none (any more) in its source and locale.</summary>
    public const string Gone = "documentGone";

    /// <summary>
    /// Checks a webhook's document settings against the model: <c>include</c> is <c>document</c> or absent; <c>where</c>
    /// and <c>select</c> need it; it needs an events webhook whose every pattern matches entry events only; <c>where</c>
    /// and <c>select</c> parse as the Query API's do for a listing of the webhook's types (refused with the same typed
    /// reasons). <paramref name="pointer"/> prefixes the error pointers (empty for an operation's input).
    /// </summary>
    public static void Check(QueryEngine? engine, string kind, IReadOnlyList<string> events, IReadOnlyList<string> types, string? include, JsonObject? where, string? select,
        string pointer = "")
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(types);
        if (include is not null && include != Document)
        {
            throw Fail.Usage(UsageReason.BadInput, $"include is '{Document}' or absent, not '{include}'.", errors: [new ProblemError($"{pointer}/include", "badInput", include)]);
        }
        if (include is null)
        {
            if (where is not null || select is not null)
            {
                throw Fail.Usage(UsageReason.BadInput, "where and select filter and shape the document a delivery carries, so they need include: \"document\".",
                    "Add include: \"document\", or leave where and select out.", [new ProblemError($"{pointer}/{(where is not null ? "where" : "select")}", "badInput", "needs include")]);
            }
            return;
        }
        if (kind != WebhookKinds.Events)
        {
            throw Fail.Usage(UsageReason.BadInput, "Only an events webhook carries documents; a revalidate webhook carries cache tags.",
                errors: [new ProblemError($"{pointer}/include", "badInput", kind)]);
        }
        foreach (var pattern in events)
        {
            var matched = EventCatalog.Matching(pattern);
            if (matched.Count == 0 || !matched.All(EventCatalog.IsEntryEvent))
            {
                var others = matched.Where(t => !EventCatalog.IsEntryEvent(t)).Take(3).ToList();
                throw Fail.Usage(UsageReason.BadInput,
                    matched.Count == 0
                        ? $"'{pattern}' matches no event type, so a webhook carrying documents can't get it."
                        : $"'{pattern}' matches events that aren't about one entry ({string.Join(", ", others)}), and only entry events carry documents.",
                    "Subscribe to entry events (entry.published, entry.draftSaved, …); events.types lists which carry a document.",
                    [new ProblemError($"{pointer}/events", "badInput", pattern)]);
            }
        }
        if (engine is null)
        {
            throw new InvalidOperationException("Aronia: webhooks that carry documents need the query engine (AddAronia registers it).");
        }
        var schemaTypes = engine.DeliveryTypes(types);
        engine.DeliveryWhere(where, schemaTypes);
        engine.DeliverySelection(select, schemaTypes);
    }

    /// <summary>
    /// Every locale an event names (its <c>locale</c>, its parts' and routes' locales, and on a publish of the invariant
    /// part every locale the entry is live in), or null when it names none (an invariant part alone, or an event without
    /// locales): then every locale the entry's sites have.
    /// </summary>
    internal static HashSet<string>? LocalesOf(EventRecord e)
    {
        var locales = new HashSet<string>(StringComparer.Ordinal);
        var all = false;
        var p = e.Payload;
        if (p.ContainsKey("locale"))
        {
            if (p["locale"] is JsonValue l && l.GetValueKind() == JsonValueKind.String)
            {
                locales.Add(l.GetValue<string>());
            }
            else
            {
                all = true;
            }
        }
        foreach (var part in p["parts"] as JsonArray ?? [])
        {
            var locale = part is JsonObject o ? o["locale"] : part;
            if (locale is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                locales.Add(v.GetValue<string>());
            }
            else
            {
                all = true;
            }
        }
        foreach (var route in (p["routes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (route["locale"] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                locales.Add(v.GetValue<string>());
            }
        }
        if (all && p["locales"] is JsonArray live && e.Type == "entry.published")
        {
            // An invariant part published: the entry changed in every locale it is live in.
            foreach (var v in live.OfType<JsonValue>().Where(v => v.GetValueKind() == JsonValueKind.String))
            {
                locales.Add(v.GetValue<string>());
            }
            all = false;
        }
        // A part without a locale beside parts with one (an entry unpublished whole): the locales named are where it changed.
        return locales.Count == 0 ? null : locales;
    }

    /// <summary>The entry an entry event is about: the event's, or the one its payload names.</summary>
    internal static Guid? EntryOf(EventRecord e) =>
        e.EntryId ?? (e.Payload["entry"] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null);

    /// <summary>The fields of each type a reader may not see: those whose <c>[RequiresPermission]</c> it doesn't hold.</summary>
    internal static Dictionary<string, HashSet<string>> GatedFields(ContentSchema schema, Actor reader)
    {
        var gated = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in schema.Types)
        {
            foreach (var field in type.Fields)
            {
                if (field.Manifest.RequiresPermission is { } permission && !reader.HasPermission(permission))
                {
                    (gated.TryGetValue(type.Key, out var keys) ? keys : gated[type.Key] = new HashSet<string>(StringComparer.Ordinal)).Add(field.Key);
                }
            }
        }
        return gated;
    }

    /// <summary>The gated field a <c>where</c> names, if any (a delivery can't be filtered on what its reader can't see).</summary>
    internal static string? GatedIn(Predicate? where, Actor reader) => where switch
    {
        null => null,
        AllOf all => all.Items.Select(i => GatedIn(i, reader)).FirstOrDefault(f => f is not null),
        AnyOf any => any.Items.Select(i => GatedIn(i, reader)).FirstOrDefault(f => f is not null),
        NotPredicate not => GatedIn(not.Item, reader),
        Comparison { Field.Content.Manifest.RequiresPermission: { } permission } c when !reader.HasPermission(permission) => c.Field.Name,
        _ => null,
    };

    /// <summary>Removes the gated fields from a document and every document in it (expanded references).</summary>
    internal static void Strip(JsonNode? node, Dictionary<string, HashSet<string>> gated)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type) && gated.TryGetValue(type, out var keys) && o["fields"] is JsonObject fields)
                {
                    foreach (var key in keys)
                    {
                        fields.Remove(key);
                    }
                }
                foreach (var (_, child) in o)
                {
                    Strip(child, gated);
                }
                break;
            case JsonArray a:
                foreach (var child in a)
                {
                    Strip(child, gated);
                }
                break;
        }
    }
}

/// <summary>
/// Turns a batch of events into the deliveries of the webhooks that carry documents
/// (docs/spec/10-platform.md#documents-in-deliveries-m18-b): one per event and locale (<c>msg_{event}_{locale}</c>), with
/// the document read from the event type's source as the webhook's reader may read it now, filtered by its
/// <c>where</c> and shaped by its <c>select</c>.
/// </summary>
internal sealed class WebhookDocumentReader(IStorage storage, QueryEngine engine, AccessOptions access)
{
    private sealed record Item(WebhookRow Webhook, LoggedEvent Event, Guid Entry, DocumentSource Source, Guid? Layer, SiteDefinition Site, string Locale);

    private sealed record ReaderState(Actor? Actor, string? Warning, Predicate? Where, Selection Selection, IReadOnlyList<string> Types, Dictionary<string, HashSet<string>> Gated);

    public async ValueTask<(List<DeliveryRow> Deliveries, Dictionary<Guid, string?> Warnings)> DeliverAsync(IReadOnlyList<WebhookRow> webhooks, IReadOnlyList<LoggedEvent> events,
        DateTimeOffset now, CancellationToken ct)
    {
        var deliveries = new List<DeliveryRow>();
        var warnings = new Dictionary<Guid, string?>();
        var candidates = events.Where(e => EventCatalog.IsEntryEvent(e.Event.Type) && WebhookDocuments.EntryOf(e.Event) is not null).ToList();
        if (webhooks.Count == 0 || candidates.Count == 0)
        {
            return (deliveries, warnings);
        }
        var schema = engine.Schema;
        IReadOnlyDictionary<Guid, EntryHead> heads;
        var readers = new Dictionary<Guid, ReaderState>();
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            heads = await session.Content.GetEntryHeadsAsync([.. candidates.Select(e => WebhookDocuments.EntryOf(e.Event)!.Value).Distinct()], ct).ConfigureAwait(false);
            foreach (var webhook in webhooks)
            {
                readers[webhook.Id] = await ReaderAsync(session, schema, webhook, ct).ConfigureAwait(false);
            }
            await session.CommitAsync(ct).ConfigureAwait(false);
        }

        var items = new List<Item>();
        var empty = new List<(WebhookRow Webhook, LoggedEvent Event, string Locale, string Reason)>();
        foreach (var logged in candidates)
        {
            var e = logged.Event;
            var entry = WebhookDocuments.EntryOf(e)!.Value;
            if (!heads.TryGetValue(entry, out var head))
            {
                continue;
            }
            var source = EventCatalog.SourceOf(e.Type);
            var named = WebhookDocuments.LocalesOf(e);
            foreach (var webhook in webhooks.Where(w => w.CreatedAt <= e.At && WebhookPayloads.Matches(w, e)))
            {
                if ((webhook.Types.Count > 0 && !webhook.Types.Contains(head.Type)) || (webhook.Sites.Count > 0 && head.SiteId is not null && !webhook.Sites.Contains(head.SiteId)))
                {
                    continue;
                }
                var sites = schema.Sites.Where(s => (head.SiteId is null || s.Id == head.SiteId) && (webhook.Sites.Count == 0 || webhook.Sites.Contains(s.Id))).ToList();
                if (sites.Count == 0)
                {
                    continue;
                }
                var locales = (named ?? [.. sites.SelectMany(s => s.Locales)])
                    .Where(l => webhook.Locales.Count == 0 || webhook.Locales.Contains(l))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                foreach (var locale in locales)
                {
                    var site = sites.FirstOrDefault(s => s.Locales.Contains(locale, StringComparer.Ordinal));
                    if (site is null)
                    {
                        continue;
                    }
                    var reader = readers[webhook.Id];
                    if (reader.Actor is null)
                    {
                        empty.Add((webhook, logged, locale, source == DocumentSource.None ? "" : WebhookDocuments.Withheld));
                        continue;
                    }
                    if (source == DocumentSource.None && reader.Where is null)
                    {
                        empty.Add((webhook, logged, locale, ""));
                        continue;
                    }
                    items.Add(new Item(webhook, logged, entry, source, source == DocumentSource.Draft ? e.ChangesetId ?? Guid.Empty : null, site, locale));
                }
            }
        }

        // One read per webhook, source, layer, site and locale: the documents of every entry the batch names there.
        var read = new Dictionary<(Guid Webhook, Guid Entry, DocumentSource Source, Guid? Layer, string Locale), (bool Exists, (JsonObject Body, string? Version)? Match)>();
        foreach (var group in items.GroupBy(i => (Webhook: i.Webhook.Id, i.Source, i.Layer, Site: i.Site.Id, i.Locale)))
        {
            var first = group.First();
            var reader = readers[first.Webhook.Id];
            var shape = group.Key.Source != DocumentSource.None;
            var source = group.Key.Source == DocumentSource.Draft ? (ReadSource)new StackSource([group.Key.Layer!.Value]) : ReadSource.Published;
            var ids = group.Select(i => i.Entry).Distinct().ToList();
            var (existing, matching) = await engine.DeliveryDocumentsAsync(new ReadScope(source, first.Site, Reader.Preview), ids, group.Key.Locale,
                reader.Types.Count > 0 ? reader.Types : null, reader.Where, reader.Selection, shape, ct).ConfigureAwait(false);
            foreach (var id in ids)
            {
                read[(group.Key.Webhook, id, group.Key.Source, group.Key.Layer, group.Key.Locale)] =
                    (existing.Contains(id), matching.TryGetValue(id, out var match) ? match : null);
            }
        }

        foreach (var item in items)
        {
            var (exists, match) = read[(item.Webhook.Id, item.Entry, item.Source, item.Layer, item.Locale)];
            if (exists && match is null)
            {
                continue; // it doesn't match the webhook's where
            }
            if (item.Source == DocumentSource.None || !exists)
            {
                // No document to check the where against (none left, or none for this event): the event goes out with ids only.
                deliveries.Add(Delivery(item.Webhook, item.Event, item.Locale, null, item.Source == DocumentSource.None ? null : WebhookDocuments.Gone, now));
                continue;
            }
            var (shaped, version) = match!.Value;
            var body = (JsonObject)shaped.DeepClone();
            WebhookDocuments.Strip(body, readers[item.Webhook.Id].Gated);
            var document = new JsonObject
            {
                ["source"] = item.Source == DocumentSource.Draft ? "draft" : "published",
                ["layer"] = item.Layer is { } layer ? (layer == Guid.Empty ? "shared" : layer.ToString()) : null,
                ["version"] = version,
                ["locale"] = item.Locale,
                ["body"] = body,
            };
            deliveries.Add(Delivery(item.Webhook, item.Event, item.Locale, document, null, now));
        }
        foreach (var (webhook, logged, locale, reason) in empty)
        {
            deliveries.Add(Delivery(webhook, logged, locale, null, reason.Length == 0 ? null : reason, now));
        }
        foreach (var webhook in webhooks)
        {
            if (items.Any(i => i.Webhook.Id == webhook.Id) || empty.Any(x => x.Webhook.Id == webhook.Id))
            {
                warnings[webhook.Id] = readers[webhook.Id].Warning;
            }
        }
        return (deliveries, warnings);
    }

    private static DeliveryRow Delivery(WebhookRow webhook, LoggedEvent logged, string locale, JsonObject? document, string? reason, DateTimeOffset now)
    {
        var payload = WebhookPayloads.ForEvent(logged);
        var data = (JsonObject)payload["data"]!;
        data["locale"] = locale;
        data["document"] = document;
        if (reason is not null)
        {
            data["documentReason"] = reason;
        }
        return WebhookDispatcher.NewDelivery(webhook, $"msg_{logged.Event.Id:N}_{locale}", logged.Event.Id, logged.Event.Type, payload, now);
    }

    /// <summary>
    /// Whose rights the webhook reads with and what that lets it read: the system for a webhook from configuration, else its
    /// reader as they are now. A reader who is gone, can't read content, or would filter on a field they may not see reads
    /// nothing (the deliveries go out with ids only, and the webhook shows why).
    /// </summary>
    private async ValueTask<ReaderState> ReaderAsync(IStorageSession session, ContentSchema schema, WebhookRow webhook, CancellationToken ct)
    {
        IReadOnlyList<ContentTypeSchema> types;
        Predicate? where;
        Selection selection;
        try
        {
            types = engine.DeliveryTypes(webhook.Types);
            where = engine.DeliveryWhere(webhook.Where, types);
            selection = engine.DeliverySelection(webhook.Select, types);
        }
        catch (ProblemException problem)
        {
            return new ReaderState(null, $"The webhook's where or select no longer fits the model: {problem.Message}", null, Selection.All, [], []);
        }
        Actor reader;
        if (webhook.Reader is null)
        {
            reader = webhook.Source == "config" ? Actor.System
                : throw new InvalidOperationException($"Aronia: the webhook {webhook.Id} carries documents but has no reader.");
        }
        else
        {
            try
            {
                reader = await StoredActors.RecheckAsync(session, access, webhook.Reader, ct, lockAccess: false).ConfigureAwait(false);
            }
            catch (ProblemException problem)
            {
                return new ReaderState(null, $"{webhook.Reader.Name ?? webhook.Reader.Id}, whose rights read the documents, can't act any more ({problem.Message}). Save the webhook again to read as yourself.",
                    null, selection, [], []);
            }
        }
        if (!reader.HasPermission(Permissions.ContentRead))
        {
            return new ReaderState(null, $"{reader.Name ?? reader.Id}, whose rights read the documents, no longer has the permission {Permissions.ContentRead}.", null, selection, [], []);
        }
        var gated = WebhookDocuments.GatedFields(schema, reader);
        if (WebhookDocuments.GatedIn(where, reader) is { } field)
        {
            return new ReaderState(null, $"The webhook's where names {field}, which {reader.Name ?? reader.Id}, whose rights read the documents, may no longer see.", null, selection, [], gated);
        }
        return new ReaderState(reader, null, where, selection, [.. types.Select(t => t.Key)], gated);
    }
}
