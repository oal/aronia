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

    /// <summary>The one value <c>visibility</c> takes: deliveries carry what the public may read (M20-B).</summary>
    public const string Public = "public";

    /// <summary>The reason a delivery carries no document though its event's type has one: there is none (any more) in its source and locale.</summary>
    public const string Gone = "documentGone";

    /// <summary>The reason a delivery carries no document though its event's type has one: it is larger than <see cref="MaxSize"/>, or expands more than an answer may (<see cref="QueryOptions.MaxExpandedSize"/>).</summary>
    public const string TooLarge = "documentTooLarge";

    /// <summary>The largest document a delivery carries, in characters of the JSON sent, its own content and what it expands together.</summary>
    public const int MaxSize = 1_000_000;

    /// <summary>
    /// Checks a webhook's document settings against the model: <c>include</c> is <c>document</c> or absent; <c>where</c>
    /// and <c>select</c> need it; it needs an events webhook whose every pattern matches entry events only; <c>where</c>
    /// and <c>select</c> parse as the Query API's do for a listing of the webhook's types (refused with the same typed
    /// reasons). <paramref name="pointer"/> prefixes the error pointers (empty for an operation's input).
    /// </summary>
    public static void Check(QueryEngine? engine, string kind, IReadOnlyList<string> events, IReadOnlyList<string> types, string? include, JsonObject? where, string? select,
        string pointer = "", string? visibility = null, EventCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(types);
        catalog ??= EventCatalog.Core;
        if (include is not null && include != Document)
        {
            throw Fail.Usage(UsageReason.BadInput, $"include is '{Document}' or absent, not '{include}'.", errors: [new ProblemError($"{pointer}/include", "badInput", include)]);
        }
        if (visibility is not null && visibility != Public)
        {
            throw Fail.Usage(UsageReason.BadInput, $"visibility is '{Public}' or absent, not '{visibility}'.", "Send visibility: \"public\" to deliver only what the public may read.",
                [new ProblemError($"{pointer}/visibility", "badInput", visibility)]);
        }
        if (include is null)
        {
            if (where is not null || select is not null)
            {
                throw Fail.Usage(UsageReason.BadInput, "where and select filter and shape the document a delivery carries, so they need include: \"document\".",
                    "Add include: \"document\", or leave where and select out.", [new ProblemError($"{pointer}/{(where is not null ? "where" : "select")}", "badInput", "needs include")]);
            }
            if (visibility is not null)
            {
                throw Fail.Usage(UsageReason.BadInput, "visibility decides what documents a delivery carries, so it needs include: \"document\".",
                    "Add include: \"document\", or leave visibility out.", [new ProblemError($"{pointer}/visibility", "badInput", "needs include")]);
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
            var matched = catalog.Matching(pattern);
            if (matched.Count == 0 || !matched.All(catalog.IsEntryEvent))
            {
                var others = matched.Where(t => !catalog.IsEntryEvent(t)).Take(3).ToList();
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
        // The engine's refusals name the field they are about (the admin's form shows each under its own field).
        var schemaTypes = At($"{pointer}/types", () => engine.DeliveryTypes(types));
        At($"{pointer}/where", () => engine.DeliveryWhere(where, schemaTypes, visibility == Public ? Reader.Anonymous : null));
        At($"{pointer}/select", () => engine.DeliverySelection(select, schemaTypes));
    }

    private static void At(string pointer, Action check) => At<bool>(pointer, () =>
    {
        check();
        return true;
    });

    private static T At<T>(string pointer, Func<T> check)
    {
        try
        {
            return check();
        }
        catch (ProblemException e) when (e.Problem.Errors.Count == 0)
        {
            throw new ProblemException(e.Problem with { Errors = [new ProblemError(pointer, e.Problem.Reason ?? "badInput", e.Problem.Detail ?? e.Problem.Title)] });
        }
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

    /// <summary>
    /// What a reader may not see: the fields (and computed values) whose <c>[RequiresPermission]</c> it doesn't hold, on types, component types and
    /// plain objects, under every key a value of theirs may be under, and the <c>sys</c> values derived from them (the title
    /// from a gated title field; the URL and alternates from a gated slug or a gated field the route names). For an actor that
    /// <see cref="Actor.WithholdsPersonalData"/>, <c>[PersonalData]</c> fields too.
    /// </summary>
    internal static DocumentGate GatedFields(ContentSchema schema, Actor reader)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(reader);
        return new DocumentGate(schema, reader);
    }

    /// <summary>
    /// The gated field a <c>where</c> names, if any (a delivery can't be filtered on what its reader can't see): a field
    /// is gated when it is on any of the webhook's <paramref name="types"/>, not only the first.
    /// </summary>
    internal static string? GatedIn(Predicate? where, Actor reader, IReadOnlyList<ContentTypeSchema> types) => where switch
    {
        null => null,
        AllOf all => all.Items.Select(i => GatedIn(i, reader, types)).FirstOrDefault(f => f is not null),
        AnyOf any => any.Items.Select(i => GatedIn(i, reader, types)).FirstOrDefault(f => f is not null),
        NotPredicate not => GatedIn(not.Item, reader, types),
        Comparison { Field.Content: not null } c when types.SelectMany(t => t.Fields.Where(f => f.IsReadFrom(c.Field.Name, t))).Append(c.Field.Content)
            .Any(f => f.MissingPermission(reader) is not null) => c.Field.Name,
        _ => null,
    };

    /// <summary>
    /// Removes what the reader may not see from a document and every document in it (expanded references and reference
    /// stubs), at any depth: gated fields, and what is derived from them: <c>sys</c> values, links' URLs and an asset stub's
    /// values (nulled). A document
    /// whose personal data is left out names it in <c>withheld</c>, as an entry read does.
    /// </summary>
    internal static void Strip(JsonNode? node, DocumentGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        if (gate.Schema is null || gate.IsOpen)
        {
            return;
        }
        switch (node)
        {
            case JsonObject o:
                // An entry, a stub or a component (in rich text its type is componentType).
                var type = (Text(o["componentType"]) ?? Text(o["type"])) is { } key ? gate.Schema.FindTypeOrAlias(key) : null;
                var fields = type is null ? null : o["fields"] as JsonObject;
                if (fields is not null)
                {
                    var withheld = new List<string>();
                    StripFields(type!, fields, gate, withheld);
                    if (withheld.Count > 0)
                    {
                        // Once by each model on a host with an older one: both name what they left out.
                        o["withheld"] = new JsonArray([.. (o["withheld"] as JsonArray ?? []).Select(Text).OfType<string>().Union(withheld).Select(k => (JsonNode)k)]);
                    }
                }
                if (type is not null && o["sys"] is JsonObject sys)
                {
                    if (gate.HidesTitle(type) && sys.ContainsKey("title"))
                    {
                        sys["title"] = null;
                    }
                    if (gate.HidesUrl(type))
                    {
                        if (sys.ContainsKey("url"))
                        {
                            sys["url"] = null;
                        }
                        if (sys.ContainsKey("alternates"))
                        {
                            sys["alternates"] = new JsonObject();
                        }
                    }
                }
                if (type?.Manifest.AssetKind is not null)
                {
                    // An asset's stub has values of its fields beside sys (a document has none there).
                    foreach (var (field, values) in DocumentGate.StubValues)
                    {
                        foreach (var name in gate.HidesKey(type, field) ? values.Where(o.ContainsKey) : [])
                        {
                            o[name] = null;
                        }
                    }
                }
                if (o["ref"] is JsonObject target && o.ContainsKey("url") && Text(target["type"]) is { } linked && gate.Schema.FindTypeOrAlias(linked) is { } to && gate.HidesUrl(to))
                {
                    o["url"] = null; // an internal link: its target's URL
                }
                foreach (var (_, child) in o)
                {
                    if (child != fields || child is null)
                    {
                        Strip(child, gate);
                    }
                }
                break;
            case JsonArray a:
                foreach (var child in a)
                {
                    Strip(child, gate);
                }
                break;
        }
    }

    private static void StripFields(IFieldSet set, JsonObject fields, DocumentGate gate, List<string> withheld)
    {
        foreach (var (key, value) in fields.ToList())
        {
            var known = set.DocumentFields();
            var field = known.FirstOrDefault(f => f.IsReadFrom(key, set));
            if (known.Any(f => gate.Hides(f) && f.IsReadFrom(key, set)))
            {
                fields.Remove(key);
                if (value is not null && known.FirstOrDefault(f => gate.Withholds(f) && f.IsReadFrom(key, set)) is { } personal)
                {
                    withheld.Add(personal.Key);
                }
                continue;
            }
            switch (field?.Kind)
            {
                case FieldKind.Object when value is JsonObject inner:
                    StripFields(field.Object!, inner, gate, withheld);
                    break;
                case FieldKind.Objects when value is JsonArray items:
                    foreach (var item in items.OfType<JsonObject>().Select(i => i["fields"]).OfType<JsonObject>())
                    {
                        StripFields(field.Object!, item, gate, withheld);
                    }
                    break;
                case FieldKind.Json:
                    break; // anything at all, none of it the model's
                default:
                    Strip(value, gate);
                    break;
            }
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// The key of whose rights read a delivery's document: kind, id and token, so a person signed in through another token
    /// is another reader (the system's for a webhook from configuration). Null for no reader.
    /// </summary>
    internal static string? ReaderKey(Actor? reader) => reader is null ? null : $"{reader.Kind}:{reader.Id}:{reader.TokenId?.ToString("N") ?? ""}";

    /// <summary>
    /// The key of whose rights <paramref name="webhook"/> reads documents with now: null when it carries none, the system's
    /// for one from configuration, else its reader's. A delivery whose document another key read (or none, as deliveries
    /// stored before readers were recorded) goes without it.
    /// </summary>
    internal static string? CurrentReaderKey(WebhookRow webhook) =>
        webhook.Include is null ? null : webhook.Source == "config" ? ReaderKey(Actor.System) : ReaderKey(webhook.Reader);

    /// <summary>Whether <paramref name="delivery"/> carries a document read with other rights than <paramref name="webhook"/> reads with now.</summary>
    internal static bool ReadByAnother(DeliveryRow delivery, WebhookRow webhook) =>
        delivery.Payload["data"]?["document"] is JsonObject && (delivery.Reader is null || delivery.Reader != CurrentReaderKey(webhook));

    /// <summary>
    /// A stored delivery's payload as <paramref name="viewer"/> may see it: without the fields (and derived <c>sys</c>
    /// values) and entries of other sites it may not see, and without the document when it can't read content or the entry's site
    /// (<paramref name="heads"/>: what <see cref="EntriesOf"/> names, read for a viewer with a site limit). Another host may have read the document by
    /// the applied model, so on a host on an older one that model's fields count too.
    /// </summary>
    internal static JsonObject ForViewer(JsonObject payload, SchemaView view, Actor viewer, string type, IReadOnlyDictionary<Guid, EntryHead> heads, EventCatalog? catalog = null)
    {
        var copy = (JsonObject)payload.DeepClone();
        WebhookPayloads.DropProblemText(copy);
        if (copy["data"] is not JsonObject data || data["document"] is not JsonObject)
        {
            return copy;
        }
        if (!viewer.HasPermission(Permissions.ContentRead) || !LeaveOutOtherSites(copy, type, viewer, heads, catalog))
        {
            data["document"] = null;
            data["documentReason"] = Withheld;
            return copy;
        }
        foreach (var gate in GatesOf(view, viewer))
        {
            Strip(data["document"]!["body"], gate);
        }
        return copy;
    }

    /// <summary>The entries a delivery's document is about and holds: what <see cref="LeaveOutOtherSites"/> has to know the sites of.</summary>
    internal static void EntriesOf(JsonObject payload, string type, HashSet<Guid> ids, EventCatalog? catalog = null)
    {
        if (payload["data"] is JsonObject data && data["document"] is JsonObject document)
        {
            if (WebhookDocumentReader.EntryOfPayload(type, payload, catalog) is { } entry)
            {
                ids.Add(entry);
            }
            WebhookDocumentReader.Entries(document["body"], ids);
        }
    }

    /// <summary>
    /// Takes the entries of sites the reader doesn't read out of a delivery's document, as a reference to one that isn't live
    /// goes, and says whether the document is one the reader may have at all: its own entry known to be of a site they read.
    /// </summary>
    internal static bool LeaveOutOtherSites(JsonObject payload, string type, Actor reader, IReadOnlyDictionary<Guid, EntryHead> heads, EventCatalog? catalog = null)
    {
        if (reader.ReadableSites is null)
        {
            return true;
        }
        if (WebhookDocumentReader.EntryOfPayload(type, payload, catalog) is not { } entry || !heads.TryGetValue(entry, out var head) || !reader.ReadsSite(head.SiteId))
        {
            return false;
        }
        WebhookDocumentReader.LeaveOut(payload["data"]!["document"]!["body"], id => heads.TryGetValue(id, out var held) && !reader.ReadsSite(held.SiteId));
        return true;
    }

    /// <summary>
    /// What a reader may not see of a stored document: by this host's model and, on a host with an older one, by the applied
    /// model too, since a host on that one may have read it.
    /// </summary>
    internal static IReadOnlyList<DocumentGate> GatesOf(SchemaView view, Actor reader) =>
        [.. new[] { view.Schema, view.StoredSchema }.Distinct().Select(s => GatedFields(s, reader))];
}

/// <summary>What a reader may not see of documents: fields, and the types whose title or URL comes from one (<see cref="WebhookDocuments.GatedFields"/>).</summary>
internal sealed class DocumentGate
{
    private readonly Actor? _reader;
    private readonly bool _publicOnly;
    private readonly HashSet<string> _titles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _urls = new(StringComparer.Ordinal);

    /// <summary>For no reader: nothing is left out.</summary>
    public static DocumentGate Open { get; } = new(null, null);

    internal DocumentGate(ContentSchema? schema, Actor? reader, bool publicOnly = false)
    {
        (Schema, _reader, _publicOnly) = (schema, reader, publicOnly);
        IsOpen = schema is null || !schema.Types.SelectMany(t => t.DocumentFields).Concat(schema.Objects.SelectMany(o => o.Fields)).Any(Hides);
        if (IsOpen)
        {
            return;
        }
        foreach (var type in schema!.Types)
        {
            bool Gated(string? key) => key is not null && type.FindField(key) is { } field && Hides(field);
            // An asset without a title goes by its file's name.
            if (type.TitleFields.Any(Gated) || (type.Manifest.AssetKind is not null && type.Fields.Any(f => f.Kind == FieldKind.Blob && Hides(f))))
            {
                _titles.Add(type.Key);
            }
            if (type.Fields.Any(f => f.Kind == FieldKind.Slug && Hides(f)) || (type.Route?.Tokens ?? []).Any(t => t.Kind switch
            {
                RouteTokenKind.Field => Gated(t.Field),
                // The reference, and the field its target gives to the path.
                RouteTokenKind.Reference => Gated(t.Field) || (type.FindField(t.Field!)?.Targets ?? []).Any(target => schema.FindType(target)?.FindField(t.TargetField!) is { } segment && Hides(segment)),
                _ => false,
            }))
            {
                _urls.Add(type.Key);
            }
        }
    }

    public ContentSchema? Schema { get; }

    /// <summary>Whether the reader may see every field there is.</summary>
    public bool IsOpen { get; }

    /// <summary>A field the reader may not see; for what the public reads (a <c>visibility: public</c> webhook), one whose visibility leaves it out.</summary>
    public bool Hides(FieldSchema field) =>
        (_reader is not null && (field.MissingPermission(_reader) is not null || Withholds(field))) || (_publicOnly && !field.Admits(Reader.Anonymous));

    /// <summary>Whether the field is left out as personal data.</summary>
    public bool Withholds(FieldSchema field) => _reader is { WithholdsPersonalData: true } && field.PersonalData;

    /// <summary>The values an asset's stub takes from the asset's fields, by field (<c>ReferenceExpander</c>'s stub, and the presets a selection adds).</summary>
    public static IReadOnlyList<(string Field, string[] Values)> StubValues { get; } =
        [("alt", ["alt"]), ("blob", ["url", "mediaType", "width", "height", "focalPoint", "placeholder", "presets"])];

    /// <summary>Whether a value stored under <paramref name="key"/> is of a field the reader may not see.</summary>
    public bool HidesKey(ContentTypeSchema type, string key) => type.DocumentFields.Any(f => Hides(f) && f.IsReadFrom(key, type));

    public bool HidesTitle(ContentTypeSchema type) => _titles.Contains(type.Key);

    public bool HidesUrl(ContentTypeSchema type) => _urls.Contains(type.Key);
}

/// <summary>
/// Turns a batch of events into the deliveries of the webhooks that carry documents
/// (docs/spec/10-platform.md#documents-in-deliveries-m18-b): one per event and locale (<c>msg_{event}_{locale}</c>), with
/// the document read from the event type's source as the webhook's reader may read it now, filtered by its
/// <c>where</c> and shaped by its <c>select</c>.
/// </summary>
internal sealed class WebhookDocumentReader(IStorage storage, QueryEngine engine, AccessOptions access, TimeProvider clock, EventCatalog? catalog = null)
{
    private readonly EventCatalog _catalog = catalog ?? EventCatalog.Core;
    private sealed record Item(WebhookRow Webhook, LoggedEvent Event, Guid Entry, DocumentSource Source, Guid? Layer, SiteDefinition Site, string Locale);

    private sealed record ReaderState(Actor? Actor, string? Warning, Predicate? Where, Selection Selection, IReadOnlyList<string> Types, DocumentGate Gated)
    {
        /// <summary>Deliveries carry only what the public may read (<c>visibility: public</c>, M20-B).</summary>
        public bool PublicOnly { get; init; }
    }

    /// <summary>
    /// A webhook reads as an authoring actor: every visibility, fields for authoring only included
    /// (docs/spec/10-platform.md#documents-in-deliveries-m18-b).
    /// </summary>
    private static readonly Reader Authoring = Reader.Preview with { SeesAuthoringFields = true };

    /// <summary>
    /// The deliveries of a batch of events. Null when their documents are more together than an answer may expand: the caller takes
    /// fewer events. A document that is too large by itself goes out as ids only (<see cref="WebhookDocuments.TooLarge"/>).
    /// </summary>
    public async ValueTask<(List<DeliveryRow> Deliveries, Dictionary<Guid, string?> Warnings)?> DeliverAsync(IReadOnlyList<WebhookRow> webhooks, IReadOnlyList<LoggedEvent> events,
        DateTimeOffset now, CancellationToken ct, IReadOnlyDictionary<Guid, string>? visibilities = null)
    {
        var deliveries = new List<DeliveryRow>();
        var warnings = new Dictionary<Guid, string?>();
        var candidates = events.Where(e => _catalog.IsEntryEvent(e.Event.Type) && WebhookDocuments.EntryOf(e.Event) is not null).ToList();
        if (webhooks.Count == 0 || candidates.Count == 0)
        {
            return (deliveries, warnings);
        }
        var view = engine.View;
        var schema = view.ReadSchema;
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

        // What the batch's events say of each entry's type and site (its draft saves name neither; its creation does).
        var described = new Dictionary<Guid, (string? Type, string? Site)>();
        foreach (var logged in candidates)
        {
            var p = logged.Event.Payload;
            if (p["type"] is JsonValue tv && tv.GetValueKind() == JsonValueKind.String)
            {
                described[WebhookDocuments.EntryOf(logged.Event)!.Value] = (tv.GetValue<string>(), p["site"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? sv.GetValue<string>() : null);
            }
        }
        var items = new List<Item>();
        var empty = new List<(WebhookRow Webhook, LoggedEvent Event, string Locale, string Reason)>();
        foreach (var logged in candidates)
        {
            var e = logged.Event;
            var entry = WebhookDocuments.EntryOf(e)!.Value;
            var source = _catalog.SourceOf(e.Type);
            var named = WebhookDocuments.LocalesOf(e);
            if (!heads.TryGetValue(entry, out var head))
            {
                // The entry's row is gone (a created entry removed, or its changeset abandoned, before the dispatcher read
                // the event): no document to read, so its events go out with ids only, filtered by what the event says.
                var (type, siteId) = described.TryGetValue(entry, out var known) ? known : (null, null);
                foreach (var webhook in webhooks.Where(w => w.CreatedAt <= e.At && WebhookPayloads.Matches(w, e)))
                {
                    if ((webhook.Types.Count > 0 && (type is null || !webhook.Types.Contains(type))) || (webhook.Sites.Count > 0 && siteId is not null && !webhook.Sites.Contains(siteId)))
                    {
                        continue;
                    }
                    var goneSites = schema.Sites.Where(s => (siteId is null || s.Id == siteId) && (webhook.Sites.Count == 0 || webhook.Sites.Contains(s.Id)));
                    foreach (var locale in (named ?? [.. goneSites.SelectMany(s => s.Locales)]).Where(l => webhook.Locales.Count == 0 || webhook.Locales.Contains(l)).Distinct(StringComparer.Ordinal))
                    {
                        empty.Add((webhook, logged, locale, source == DocumentSource.None ? "" : WebhookDocuments.Gone));
                    }
                }
                continue;
            }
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
                    if (reader.Actor is null || !reader.Actor.ReadsSite(head.SiteId))
                    {
                        // Ids only for an entry the reader doesn't read, whatever the where says: it isn't asked of what they don't see.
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
        // Together they may expand, and come to, what one answer may expand; those of a single event each as much.
        var together = events.Count > 1 ? new ExpansionBudget(engine.Options.MaxExpandedSize) : null;
        var read = new Dictionary<(Guid Webhook, Guid Entry, DocumentSource Source, Guid? Layer, string Locale), (bool Exists, (JsonObject Body, string? Version)? Match, string? LeftOut)>();
        long total = 0;
        var sitesOf = heads.ToDictionary(h => h.Key, h => h.Value.SiteId);
        foreach (var group in items.GroupBy(i => (Webhook: i.Webhook.Id, i.Source, i.Layer, Site: i.Site.Id, i.Locale)))
        {
            var first = group.First();
            var reader = readers[first.Webhook.Id];
            var shape = group.Key.Source != DocumentSource.None;
            var source = group.Key.Source == DocumentSource.Draft ? (ReadSource)new StackSource([group.Key.Layer!.Value]) : ReadSource.Published;
            var ids = group.Select(i => i.Entry).Distinct().ToList();
            if (reader.PublicOnly && group.Key.Source == DocumentSource.Draft)
            {
                // The public reads no draft (M20-D's verification of M20-B): a draft event goes out with ids only.
                foreach (var id in ids)
                {
                    read[(group.Key.Webhook, id, group.Key.Source, group.Key.Layer, group.Key.Locale)] = (true, null, WebhookDocuments.Withheld);
                }
                continue;
            }
            var budget = together ?? new ExpansionBudget(engine.Options.MaxExpandedSize);
            IReadOnlySet<Guid> existing, withheld;
            IReadOnlyDictionary<Guid, (JsonObject Body, string? Version)> matching;
            try
            {
                (existing, matching, withheld) = await engine.DeliveryDocumentsAsync(new ReadScope(source, first.Site, Authoring) { View = view, Preview = source is StackSource, Budget = budget }, ids,
                    group.Key.Locale, reader.Types.Count > 0 ? reader.Types : null, reader.Where, reader.Selection, shape, ct, reader.PublicOnly ? Reader.Anonymous : null).ConfigureAwait(false);
            }
            catch (ProblemException) when (budget.Exceeded)
            {
                if (together is not null)
                {
                    return null;
                }
                // Only what matches the webhook's where is expanded, so it is one to deliver.
                foreach (var id in ids)
                {
                    read[(group.Key.Webhook, id, group.Key.Source, group.Key.Layer, group.Key.Locale)] = (true, null, WebhookDocuments.TooLarge);
                }
                continue;
            }
            if (reader.Actor!.ReadableSites is not null)
            {
                // What its documents hold of sites the reader doesn't read goes, as a reference to an entry that isn't live does.
                var held = new HashSet<Guid>();
                foreach (var (body, _) in matching.Values)
                {
                    Entries(body, held);
                }
                held.ExceptWith(sitesOf.Keys);
                if (held.Count > 0)
                {
                    await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
                    foreach (var (id, head) in await session.Content.GetEntryHeadsAsync(held, ct).ConfigureAwait(false))
                    {
                        sitesOf[id] = head.SiteId;
                    }
                }
                foreach (var (body, _) in matching.Values)
                {
                    LeaveOut(body, id => sitesOf.TryGetValue(id, out var site) && !reader.Actor.ReadsSite(site));
                }
            }
            foreach (var id in ids)
            {
                (JsonObject Body, string? Version)? match = null;
                var leftOut = withheld.Contains(id) ? WebhookDocuments.Withheld : null;
                if (matching.TryGetValue(id, out var found))
                {
                    WebhookDocuments.Strip(found.Body, reader.Gated);
                    var size = found.Body.ToJsonString().Length;
                    if (size > WebhookDocuments.MaxSize)
                    {
                        leftOut = WebhookDocuments.TooLarge;
                    }
                    else
                    {
                        match = found;
                        total += (long)size * group.Count(i => i.Entry == id);
                    }
                }
                read[(group.Key.Webhook, id, group.Key.Source, group.Key.Layer, group.Key.Locale)] = (existing.Contains(id), match, leftOut);
            }
            if (together is not null && total > engine.Options.MaxExpandedSize)
            {
                return null;
            }
        }

        foreach (var item in items)
        {
            var (exists, match, leftOut) = read[(item.Webhook.Id, item.Entry, item.Source, item.Layer, item.Locale)];
            if (leftOut is not null)
            {
                // Not for the public (visibility: public), or too large: the event goes out with ids only, whatever the where says of one that isn't for the public.
                deliveries.Add(Delivery(item.Webhook, item.Event, item.Locale, null, leftOut, now, null, visibilities));
                continue;
            }
            if (exists && match is null)
            {
                continue; // it doesn't match the webhook's where
            }
            if (item.Source == DocumentSource.None || !exists)
            {
                // No document to check the where against (none left, or none for this event): the event goes out with ids only.
                deliveries.Add(Delivery(item.Webhook, item.Event, item.Locale, null, item.Source == DocumentSource.None ? null : WebhookDocuments.Gone, now, null, visibilities));
                continue;
            }
            var (shaped, version) = match!.Value;
            var body = (JsonObject)shaped.DeepClone();
            var document = new JsonObject
            {
                ["source"] = item.Source == DocumentSource.Draft ? "draft" : "published",
                ["layer"] = item.Layer is { } layer ? (layer == Guid.Empty ? "shared" : layer.ToString()) : null,
                ["version"] = version,
                ["locale"] = item.Locale,
                ["body"] = body,
            };
            deliveries.Add(Delivery(item.Webhook, item.Event, item.Locale, document, null, now, WebhookDocuments.ReaderKey(readers[item.Webhook.Id].Actor), visibilities));
        }
        foreach (var (webhook, logged, locale, reason) in empty)
        {
            deliveries.Add(Delivery(webhook, logged, locale, null, reason.Length == 0 ? null : reason, now, null, visibilities));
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

    /// <summary>
    /// Claimed deliveries as their webhooks' readers may read them now, for each attempt to send one (a retry and a redelivery
    /// included): a document goes without what its reader may not see any more, and without the document
    /// (<c>documentWithheld</c>) when the reader reads nothing, as at dispatch. A <c>visibility: public</c> webhook's delivery
    /// goes by what the public reads now, as at dispatch: ids only for an entry that isn't public any more, and a document
    /// without the fields whose visibility leaves the public out and the entries in it the public doesn't read. An entry of a site
    /// the reader doesn't read goes with ids only, and out of the documents that hold it. The rights
    /// are read once per webhook, the visibilities once for the claim. The stored payload keeps what is left out when sent;
    /// a document withheld for its reader is gone from it.
    /// </summary>
    public async ValueTask<IReadOnlyList<DeliveryRow>> AsReadNowAsync(IStorageSession session, IReadOnlyDictionary<Guid, WebhookRow> webhooks, IReadOnlyList<DeliveryRow> claimed,
        DateTimeOffset now, CancellationToken ct)
    {
        var view = engine.View;
        bool ForThePublic(DeliveryRow d) => webhooks.TryGetValue(d.WebhookId, out var w) && w.Visibility == WebhookDocuments.Public;
        var ids = new HashSet<Guid>();
        foreach (var delivery in claimed.Where(ForThePublic))
        {
            if (EntryOfDelivery(delivery) is { } entry)
            {
                ids.Add(entry);
            }
            Entries(At(At(delivery.Payload["data"], "document"), "body"), ids);
        }
        var visibilities = ids.Count == 0 ? new Dictionary<Guid, string>() : await session.Content.GetEffectiveVisibilitiesAsync(ids, ct).ConfigureAwait(false);
        // The entry an event is about is public only when known to be, as at dispatch; what a document holds goes only when
        // known not to be (an id that isn't an entry's is left alone).
        bool Public(Guid id) => visibilities.TryGetValue(id, out var stored) && Content.VisibilityRule.Parse(stored).IsPublic;
        bool Hidden(Guid id) => visibilities.TryGetValue(id, out var stored) && !Content.VisibilityRule.Parse(stored).IsPublic;
        var publicGates = new[] { view.Schema, view.StoredSchema }.Distinct().Select(s => new DocumentGate(s, null, publicOnly: true)).Where(g => !g.IsOpen).ToList();

        var readers = new Dictionary<Guid, (Actor? Actor, IReadOnlyList<DocumentGate> Gates)>();
        IReadOnlyDictionary<Guid, EntryHead>? heads = null;
        var warnings = new Dictionary<Guid, string?>();
        var result = new List<DeliveryRow>(claimed.Count);
        foreach (var claim in claimed)
        {
            var delivery = claim;
            if (!webhooks.TryGetValue(delivery.WebhookId, out var webhook))
            {
                result.Add(delivery);
                continue;
            }
            if (webhook.Visibility == WebhookDocuments.Public && delivery.Payload["data"] is JsonObject)
            {
                var payload = (JsonObject)delivery.Payload.DeepClone();
                var data = (JsonObject)payload["data"]!;
                if (EntryOfDelivery(delivery) is { } entry && !Public(entry))
                {
                    // As at dispatch: ids only, the entry's visibility kept, so the receiver can drop it.
                    data["visibility"] = visibilities.TryGetValue(entry, out var stored)
                        ? new JsonArray([.. Content.VisibilityRule.Parse(stored).Requirements.Select(r => (JsonNode)new JsonArray([.. r.Select(n => (JsonNode)n)]))])
                        : null;
                    IdsOnly(data);
                }
                else if (At(data["document"], "body") is JsonObject body && !Shaped(data, () =>
                {
                    LeaveOut(body, Hidden);
                    foreach (var gate in publicGates)
                    {
                        WebhookDocuments.Strip(body, gate);
                    }
                }))
                {
                    IdsOnly(data);
                }
                delivery = delivery with { Payload = payload };
            }
            if (At(delivery.Payload["data"], "document") is not JsonObject)
            {
                result.Add(delivery);
                continue;
            }
            if (!readers.TryGetValue(webhook.Id, out var reader))
            {
                var state = await ReaderAsync(session, view.ReadSchema, webhook, ct).ConfigureAwait(false);
                var actor = state.Actor;
                warnings[webhook.Id] = state.Warning;
                readers[webhook.Id] = reader = (actor, actor is null ? [] : [.. WebhookDocuments.GatesOf(view, actor).Where(g => !g.IsOpen)]);
            }
            if (reader.Actor is null)
            {
                await session.Platform.WithholdDeliveryDocumentsAsync(webhook.Id, delivery.Id, null, ct).ConfigureAwait(false);
                result.Add(await session.Platform.GetDeliveryAsync(delivery.Id, ct).ConfigureAwait(false) is { } stored ? stored with { Payload = Withheld(stored.Payload, delivery.Payload) } : delivery);
                continue;
            }
            if (reader.Actor.ReadableSites is not null)
            {
                if (heads is null)
                {
                    // Once for the claim, and only when a reader of one of its deliveries has a site limit.
                    var held = new HashSet<Guid>();
                    foreach (var other in claimed)
                    {
                        WebhookDocuments.EntriesOf(other.Payload, other.Type, held, _catalog);
                    }
                    heads = await session.Content.GetEntryHeadsAsync(held, ct).ConfigureAwait(false);
                }
                var payload = delivery == claim ? (JsonObject)delivery.Payload.DeepClone() : delivery.Payload;
                var data = (JsonObject)payload["data"]!;
                var reads = false;
                if (!Shaped(data, () => reads = WebhookDocuments.LeaveOutOtherSites(payload, delivery.Type, reader.Actor, heads, _catalog)) || !reads)
                {
                    data["document"] = null;
                    data["documentReason"] = WebhookDocuments.Withheld;
                }
                delivery = delivery with { Payload = payload };
                if (data["document"] is null)
                {
                    result.Add(delivery);
                    continue;
                }
            }
            if (reader.Gates.Count > 0)
            {
                var payload = delivery == claim ? (JsonObject)delivery.Payload.DeepClone() : delivery.Payload;
                var data = (JsonObject)payload["data"]!;
                if (!Shaped(data, () =>
                {
                    foreach (var gate in reader.Gates)
                    {
                        WebhookDocuments.Strip(At(data["document"], "body"), gate);
                    }
                }))
                {
                    IdsOnly(data);
                }
                delivery = delivery with { Payload = payload };
            }
            result.Add(delivery);
        }
        if (warnings.Count > 0)
        {
            // As at dispatch: the webhook shows why its documents are withheld (a where or select that no longer fits the model,
            // a reader who can't read), or that nothing is wrong any more.
            await session.Platform.SetWebhookDocumentWarningsAsync(warnings, now, ct).ConfigureAwait(false);
        }
        return result;

        // A document that can't be shaped goes out withheld, never held back: a claim that threw would stop the sender on it.
        static bool Shaped(JsonObject data, Action shape)
        {
            try
            {
                shape();
                return true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return false;
            }
        }

        // Ids only, as dispatch sends what it doesn't send a document of.
        static void IdsOnly(JsonObject data)
        {
            data["payload"] = null;
            data["cacheTags"] = new JsonArray();
            data["document"] = null;
            data["documentReason"] = WebhookDocuments.Withheld;
        }

        // A withheld document, beside what the public webhook's reshaping left out of the rest.
        static JsonObject Withheld(JsonObject stored, JsonObject sent)
        {
            var payload = (JsonObject)sent.DeepClone();
            payload["data"]!["document"] = At(stored["data"], "document")?.DeepClone();
            payload["data"]!["documentReason"] = At(stored["data"], "documentReason")?.DeepClone();
            return payload;
        }
    }

    /// <summary>The entry an entry event's delivery is about.</summary>
    private Guid? EntryOfDelivery(DeliveryRow delivery) => EntryOfPayload(delivery.Type, delivery.Payload, _catalog);

    internal static Guid? EntryOfPayload(string type, JsonObject payload, EventCatalog? catalog = null) =>
        (catalog ?? EventCatalog.Core).IsEntryEvent(type) && payload["data"] is JsonObject data &&
        (Id(data["entryId"]) ?? Id(At(data["payload"], "entry"))) is { } id ? id : null;

    /// <summary>A property of an object, and null for anything else (a value where an object was expected never throws).</summary>
    private static JsonNode? At(JsonNode? node, string key) => node is JsonObject o ? o[key] : null;

    /// <summary>The shared entry a component holds: a list's item (<c>sys.ref</c>) or a rich-text node's attrs (<c>attrs.sys.ref</c>).</summary>
    private static Guid? SharedOf(JsonObject o) => Id(At(At(o, "sys"), "ref")) ?? Id(At(At(At(o, "attrs"), "sys"), "ref"));

    private static Guid? Id(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null;

    /// <summary>The entries a document holds: references' stubs, expanded documents, internal links and shared components.</summary>
    internal static void Entries(JsonNode? node, HashSet<Guid> ids)
    {
        switch (node)
        {
            case JsonObject o:
                if (Id(o["id"]) is { } id)
                {
                    ids.Add(id);
                }
                if (SharedOf(o) is { } shared)
                {
                    ids.Add(shared);
                }
                foreach (var (_, child) in o)
                {
                    Entries(child, ids);
                }
                break;
            case JsonArray a:
                foreach (var child in a)
                {
                    Entries(child, ids);
                }
                break;
        }
    }

    /// <summary>
    /// Leaves out of a document what is about an entry its reader (the public, or one with a site limit) doesn't read, as the shaper does for a reader who doesn't
    /// see it: a stub, an expanded document, a field's internal link and a shared component go (null, or out of their list); a
    /// rich-text link keeps its target's id without its title, URL and resolved <c>url</c>. Returns whether
    /// <paramref name="node"/> itself goes. <paramref name="linkMarkAttrs"/> says the node is a link mark's attributes.
    /// </summary>
    internal static bool LeaveOut(JsonNode? node, Func<Guid, bool> hidden, bool linkMarkAttrs = false)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["kind"] is JsonValue kind && kind.TryGetValue<string>(out var text) && text == "internal" && o["ref"] is JsonObject target && Id(target["id"]) is { } linked && hidden(linked))
                {
                    if (!linkMarkAttrs)
                    {
                        return true; // a field's internal link
                    }
                    // A rich-text link mark: the link stays (its ref is required), without its target's title and URL.
                    if (target["sys"] is JsonObject linkSys)
                    {
                        linkSys["title"] = null;
                        linkSys["url"] = null;
                        linkSys["locale"] = null;
                    }
                    if (o.ContainsKey("url"))
                    {
                        o["url"] = null;
                    }
                    return false;
                }
                if (Id(o["id"]) is { } id && o.ContainsKey("type") && hidden(id))
                {
                    return true; // a stub or an expanded document
                }
                if (SharedOf(o) is { } shared && hidden(shared))
                {
                    return true; // a shared component: out of its list, or a rich-text block out of the document's content
                }
                var isLinkMark = (string?)o["type"] == "link";
                foreach (var (key, child) in o.ToList())
                {
                    if (LeaveOut(child, hidden, isLinkMark && key == "attrs"))
                    {
                        o[key] = null;
                    }
                }
                return false;
            case JsonArray a:
                for (var i = a.Count - 1; i >= 0; i--)
                {
                    if (LeaveOut(a[i], hidden))
                    {
                        a.RemoveAt(i);
                    }
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>Whether the public reads the event's entry now (its effective visibility as dispatched; unknown is no).</summary>
    private static bool ReadByThePublic(LoggedEvent logged, IReadOnlyDictionary<Guid, string>? visibilities) =>
        WebhookDocuments.EntryOf(logged.Event) is { } entry && visibilities is not null && visibilities.TryGetValue(entry, out var stored) &&
        Content.VisibilityRule.Parse(stored).IsPublic;

    private DeliveryRow Delivery(WebhookRow webhook, LoggedEvent logged, string locale, JsonObject? document, string? reason, DateTimeOffset now, string? reader,
        IReadOnlyDictionary<Guid, string>? visibilities)
    {
        var payload = WebhookPayloads.ForEvent(logged, visibilities, _catalog);
        var data = (JsonObject)payload["data"]!;
        if (webhook.Visibility == WebhookDocuments.Public && (reason == WebhookDocuments.Withheld || !ReadByThePublic(logged, visibilities)))
        {
            // Ids only for what the public doesn't read (M20's verification fixes): an event's payload and cache tags name
            // its routes, moved paths and changed fields. The entry's visibility stays, so the receiver can drop it.
            data["payload"] = null;
            data["cacheTags"] = new JsonArray();
            reason ??= WebhookDocuments.Withheld;
        }
        data["locale"] = locale;
        data["document"] = document;
        if (reason is not null)
        {
            data["documentReason"] = reason;
        }
        return WebhookDispatcher.NewDelivery(webhook, $"msg_{logged.Event.Id:N}_{locale}", logged.Event.Id, logged.Event.Type, payload, now) with { Reader = reader };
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
            types = engine.DeliveryTypes(webhook.Types, schema);
            where = engine.DeliveryWhere(webhook.Where, types, webhook.Visibility == WebhookDocuments.Public ? Reader.Anonymous : null);
            selection = engine.DeliverySelection(webhook.Select, types, schema);
        }
        catch (ProblemException problem)
        {
            return new ReaderState(null, $"The webhook's where or select no longer fits the model: {problem.Message}", null, Selection.All, [], DocumentGate.Open);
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
                reader = await StoredActors.RecheckAsync(session, access, webhook.Reader, clock.GetUtcNow(), ct, lockAccess: false).ConfigureAwait(false);
            }
            catch (ProblemException problem)
            {
                return new ReaderState(null, $"{webhook.Reader.Name ?? webhook.Reader.Id}, whose rights read the documents, can't act any more ({problem.Message}). Save the webhook again to read as yourself.",
                    null, selection, [], DocumentGate.Open);
            }
        }
        if (!reader.HasPermission(Permissions.ContentRead))
        {
            return new ReaderState(null, $"{reader.Name ?? reader.Id}, whose rights read the documents, no longer has the permission {Permissions.ContentRead}.", null, selection, [], DocumentGate.Open);
        }
        var gated = WebhookDocuments.GatedFields(schema, reader);
        if (WebhookDocuments.GatedIn(where, reader, types) is { } field)
        {
            return new ReaderState(null, $"The webhook's where names {field}, which {reader.Name ?? reader.Id}, whose rights read the documents, may no longer see.", null, selection, [], gated);
        }
        return new ReaderState(reader, null, where, selection, [.. types.Select(t => t.Key)], gated) { PublicOnly = webhook.Visibility == WebhookDocuments.Public };
    }
}
