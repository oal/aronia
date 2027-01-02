using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Events;

/// <summary>Which document a delivery of an event carries (docs/spec/10-platform.md#documents-in-deliveries-m18-b).</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<DocumentSource>))]
public enum DocumentSource
{
    /// <summary>None: the delivery carries ids only (<c>document: null</c>).</summary>
    None,

    /// <summary>The entry's published document.</summary>
    Published,

    /// <summary>The entry's draft in the event's layer (the shared draft, or the changeset the event names), as a preview reads it.</summary>
    Draft,
}

/// <summary>An event type as <c>events.types</c> describes it: its retention, its document source, whether it is about an entry, and its label.</summary>
public sealed record EventTypeDescription(string Name, EventRetention Retention, DocumentSource Document, bool Entry, LocalizedText Label);

/// <summary>
/// An event type a module registers with <c>cms.AddEventTypes(…)</c> (docs/spec/10-platform.md#modules): its name, its
/// retention class and its labels in English and Norwegian. Module event types carry no document and are not about an
/// entry; adding either later breaks nobody.
/// </summary>
public sealed record ModuleEventType(EventType Type, LocalizedText Label)
{
    public ModuleEventType(string name, EventRetention retention, string labelEn, string labelNb)
        : this(new EventType(name, retention), new LocalizedText(labelEn, labelNb))
    {
    }
}

/// <summary>
/// What each event type is about (docs/spec/10-platform.md#documents-in-deliveries-m18-b): the one place that says which
/// document a delivery of it carries, whether it is an entry event (where a webhook's <c>where</c> and <c>select</c> are
/// allowed) and how the admin and the CLI name it. The core's event types need a row here; a module registers its own
/// types with <c>cms.AddEventTypes(…)</c>. The host's catalog is a service made from the core's types and the registered
/// ones.
/// </summary>
public sealed class EventCatalog
{
    private static readonly Dictionary<string, (DocumentSource Source, bool Entry, string En, string Nb)> Rows = new(StringComparer.Ordinal)
    {
        ["entry.created"] = (DocumentSource.Draft, true, "Entry created", "Oppføring opprettet"),
        ["entry.draftSaved"] = (DocumentSource.Draft, true, "Draft saved", "Utkast lagret"),
        ["entry.variantCreated"] = (DocumentSource.Draft, true, "Language variant added", "Språkvariant lagt til"),
        ["entry.published"] = (DocumentSource.Published, true, "Entry published", "Oppføring publisert"),
        ["entry.unpublished"] = (DocumentSource.None, true, "Entry unpublished", "Oppføring avpublisert"),
        ["entry.deleted"] = (DocumentSource.None, true, "Entry deleted", "Oppføring slettet"),
        ["entry.restored"] = (DocumentSource.Published, true, "Entry restored", "Oppføring gjenopprettet"),
        ["entry.draftRebased"] = (DocumentSource.Draft, true, "Draft updated by a publish", "Utkast oppdatert av en publisering"),
        ["entry.moved"] = (DocumentSource.Published, true, "Entry moved", "Oppføring flyttet"),
        ["entry.visibilityChanged"] = (DocumentSource.Published, true, "Visibility changed", "Synlighet endret"),
        ["entry.publishUntilChanged"] = (DocumentSource.Published, true, "Publish end time changed", "Avpubliseringstidspunkt endret"),
        ["entry.publishUntilFailed"] = (DocumentSource.None, true, "Entry could not be unpublished at its end time", "Oppføringen kunne ikke avpubliseres ved avpubliseringstidspunktet"),
        ["entry.checkpointSaved"] = (DocumentSource.Draft, true, "Draft checkpoint saved", "Lagringspunkt for utkast lagret"),
        ["entry.draftDiscarded"] = (DocumentSource.None, true, "Draft discarded", "Utkast forkastet"),
        ["draft.leaseTakenOver"] = (DocumentSource.None, true, "Editing taken over", "Redigering tatt over"),
        ["changeset.created"] = (DocumentSource.None, false, "Changeset created", "Endringssett opprettet"),
        ["changeset.updated"] = (DocumentSource.None, false, "Changeset updated", "Endringssett oppdatert"),
        ["changeset.entryAdded"] = (DocumentSource.Draft, true, "Entry added to a changeset", "Oppføring lagt til i et endringssett"),
        ["changeset.entryRemoved"] = (DocumentSource.None, true, "Entry removed from a changeset", "Oppføring fjernet fra et endringssett"),
        ["changeset.changeAdded"] = (DocumentSource.Draft, true, "Change added to a changeset", "Endring lagt til i et endringssett"),
        ["changeset.scheduled"] = (DocumentSource.None, false, "Changeset scheduled", "Endringssett planlagt"),
        ["changeset.unscheduled"] = (DocumentSource.None, false, "Changeset unscheduled", "Planlagt publisering av endringssett avbrutt"),
        ["changeset.published"] = (DocumentSource.None, false, "Changeset published", "Endringssett publisert"),
        ["changeset.failed"] = (DocumentSource.None, false, "Changeset failed to publish", "Endringssett kunne ikke publiseres"),
        ["changeset.abandoned"] = (DocumentSource.None, false, "Changeset abandoned", "Endringssett forkastet"),
        ["changeset.reviewRequested"] = (DocumentSource.None, false, "Review requested", "Gjennomgang bedt om"),
        ["changeset.approved"] = (DocumentSource.None, false, "Changeset approved", "Endringssett godkjent"),
        ["changeset.rejected"] = (DocumentSource.None, false, "Changes requested", "Endringer etterspurt"),
        ["changeset.approvalDropped"] = (DocumentSource.None, false, "Approval dropped", "Godkjenning trukket tilbake"),
        ["comment.created"] = (DocumentSource.None, true, "Comment written", "Kommentar skrevet"),
        ["comment.replied"] = (DocumentSource.None, true, "Comment answered", "Kommentar besvart"),
        ["comment.fixed"] = (DocumentSource.None, true, "Comment marked as fixed", "Kommentar merket som rettet"),
        ["comment.resolved"] = (DocumentSource.None, true, "Comment resolved", "Kommentar løst"),
        ["comment.reopened"] = (DocumentSource.None, true, "Comment opened again", "Kommentar åpnet igjen"),
        ["comment.deleted"] = (DocumentSource.None, true, "Comment deleted", "Kommentar slettet"),
        ["schema.planApproved"] = (DocumentSource.None, false, "Schema plan approved", "Skjemaplan godkjent"),
        ["schema.applied"] = (DocumentSource.None, false, "Schema applied", "Skjema tatt i bruk"),
        ["operation.refused"] = (DocumentSource.None, false, "Operation refused", "Operasjon avvist"),
        ["token.created"] = (DocumentSource.None, false, "Token created", "Token opprettet"),
        ["token.revoked"] = (DocumentSource.None, false, "Token revoked", "Token tilbakekalt"),
        ["authorization.created"] = (DocumentSource.None, false, "Connection authorized", "Tilkobling godkjent"),
        ["authorization.revoked"] = (DocumentSource.None, false, "Connection revoked", "Tilkobling tilbakekalt"),
        ["user.invited"] = (DocumentSource.None, false, "User invited", "Bruker invitert"),
        ["user.joined"] = (DocumentSource.None, false, "User joined", "Bruker ble med"),
        ["user.provisioned"] = (DocumentSource.None, false, "User provisioned", "Bruker opprettet fra innlogging"),
        ["user.passkeyAdded"] = (DocumentSource.None, false, "Passkey added", "Passnøkkel lagt til"),
        ["user.passkeyRemoved"] = (DocumentSource.None, false, "Passkey removed", "Passnøkkel fjernet"),
        ["user.rolesChanged"] = (DocumentSource.None, false, "User roles changed", "Brukerroller endret"),
        ["user.preferencesChanged"] = (DocumentSource.None, false, "User preferences changed", "Brukerinnstillinger endret"),
        ["user.disabled"] = (DocumentSource.None, false, "User disabled", "Bruker deaktivert"),
        ["user.enabled"] = (DocumentSource.None, false, "User enabled", "Bruker aktivert"),
        ["user.deleted"] = (DocumentSource.None, false, "User deleted", "Bruker slettet"),
        ["user.invitationRevoked"] = (DocumentSource.None, false, "Invitation revoked", "Invitasjon trukket tilbake"),
        ["user.recovered"] = (DocumentSource.None, false, "Account recovered", "Konto gjenopprettet"),
        ["user.recoveryLinkMade"] = (DocumentSource.None, false, "Recovery link made", "Gjenopprettingslenke laget"),
        ["client.registered"] = (DocumentSource.None, false, "Client registered", "Klient registrert"),
        ["client.secretRotated"] = (DocumentSource.None, false, "Client secret rotated", "Klienthemmelighet byttet"),
        ["client.deleted"] = (DocumentSource.None, false, "Client deleted", "Klient slettet"),
        ["graphql.documentsRegistered"] = (DocumentSource.None, false, "GraphQL documents registered", "GraphQL-dokumenter registrert"),
        ["environment.adopted"] = (DocumentSource.None, false, "Environment adopted", "Miljø tatt i bruk"),
        ["sync.applied"] = (DocumentSource.None, false, "Environment sync applied", "Miljøsynkronisering tatt i bruk"),
        ["content.reset"] = (DocumentSource.None, false, "Content reset", "Innhold nullstilt"),
    };

    /// <summary>The catalog of a host without module event types.</summary>
    public static EventCatalog Core { get; } = new();

    /// <summary>The parts before the dot of the core's own event types.</summary>
    private static readonly HashSet<string> CoreAreas = [.. EventTypes.All.Select(t => t.Name.Split('.')[0])];

    /// <summary>The deepest a payload may nest, counted as JSON containers from its root object (docs/spec/10-platform.md#event-log).</summary>
    public const int MaxPayloadDepth = 32;

    private readonly Dictionary<string, EventTypeDescription> _byName;

    public EventCatalog(IEnumerable<ModuleEventType>? moduleTypes = null)
    {
        var all = new List<EventTypeDescription>();
        var byName = new Dictionary<string, EventTypeDescription>(StringComparer.Ordinal);
        foreach (var type in EventTypes.All)
        {
            var description = Rows.TryGetValue(type.Name, out var row)
                ? new EventTypeDescription(type.Name, type.Retention, row.Source, row.Entry, new LocalizedText(row.En, row.Nb))
                : throw new InvalidOperationException($"The event type {type.Name} has no row in EventCatalog.");
            all.Add(description);
            byName.Add(description.Name, description);
        }
        foreach (var registered in moduleTypes ?? [])
        {
            ArgumentNullException.ThrowIfNull(registered);
            if (registered.Type is null || string.IsNullOrWhiteSpace(registered.Type.Name))
            {
                throw new InvalidOperationException("Aronia: a module event type needs a name.");
            }
            var name = registered.Type.Name;
            if (Rows.ContainsKey(name))
            {
                throw new InvalidOperationException($"Aronia: the event type '{name}' is one of the core's and can't be registered by a module.");
            }
            if (byName.ContainsKey(name))
            {
                throw new InvalidOperationException($"Aronia: the event type '{name}' was registered twice.");
            }
            if (!EventPatterns.IsName(name))
            {
                throw new InvalidOperationException($"Aronia: the event type '{name}' isn't a valid name. A module event type's name is {EventPatterns.Rule}.");
            }
            var area = name.Split('.')[0];
            if (CoreAreas.Contains(area))
            {
                throw new InvalidOperationException($"Aronia: the event type '{name}' uses the core area '{area}'. A module event type's name starts with a part that isn't one of Aronia's core event areas, such as form.submitted. A newer Aronia may have taken the area, and stored webhooks need the new name after a rename.");
            }
            if (registered.Label is null || string.IsNullOrWhiteSpace(registered.Label.En) || string.IsNullOrWhiteSpace(registered.Label.Nb))
            {
                throw new InvalidOperationException($"Aronia: the event type '{name}' needs a label in English and Norwegian.");
            }
            var description = new EventTypeDescription(name, registered.Type.Retention, DocumentSource.None, false, registered.Label);
            all.Add(description);
            byName.Add(name, description);
        }
        All = all;
        _byName = byName;
    }

    /// <summary>Every known event type, described: the core's in <see cref="EventTypes.All"/>'s order, then the modules' in registration order.</summary>
    public IReadOnlyList<EventTypeDescription> All { get; }

    /// <summary>The document a delivery of an event type carries (none for a type this host doesn't know).</summary>
    public DocumentSource SourceOf(string type) => _byName.TryGetValue(type, out var description) ? description.Document : DocumentSource.None;

    /// <summary>Whether an event type is about one entry (its events name it).</summary>
    public bool IsEntryEvent(string type) => _byName.TryGetValue(type, out var description) && description.Entry;

    /// <summary>Whether this host knows the event type.</summary>
    public bool Knows(string type) => _byName.ContainsKey(type);

    /// <summary>The description of an event type this host knows, or null.</summary>
    public EventTypeDescription? Find(string type) => _byName.TryGetValue(type, out var description) ? description : null;

    /// <summary>The known event types a webhook's pattern matches (exactly, by <c>prefix.*</c> or <c>*</c>).</summary>
    public IReadOnlyList<string> Matching(string pattern) =>
        [.. All.Select(t => t.Name).Where(name => pattern == "*" || pattern == name
            || (pattern.EndsWith(".*", StringComparison.Ordinal) && name.StartsWith(pattern[..^1], StringComparison.Ordinal)))];

    /// <summary>
    /// The description of an event type a module emits: throws when the type wasn't registered with
    /// <c>cms.AddEventTypes(…)</c>, or was emitted with another retention class than it was registered with.
    /// </summary>
    public EventTypeDescription Require(EventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrWhiteSpace(type.Name) || !_byName.TryGetValue(type.Name, out var description))
        {
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' isn't registered. Register a module's event types with cms.AddEventTypes(…).");
        }
        if (description.Retention != type.Retention)
        {
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' is registered with retention class '{description.Retention.ToString().ToLowerInvariant()}', not '{type.Retention.ToString().ToLowerInvariant()}'.");
        }
        return description;
    }

    /// <summary>
    /// The payload as the stored object, checked the same way for every way to emit: serialised with
    /// <paramref name="payloadInfo"/> (native AOT), then refused when a property is given twice or it nests deeper than
    /// <see cref="MaxPayloadDepth"/> levels, so a payload can't make stored JSON unreadable by the providers or a
    /// consumer.
    /// </summary>
    internal static JsonObject PreparePayload<TPayload>(EventType type, TPayload payload, JsonTypeInfo<TPayload> payloadInfo)
    {
        ArgumentNullException.ThrowIfNull(payloadInfo);
        byte[] utf8;
        try
        {
            utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, payloadInfo);
        }
        catch (Exception ex) when (IsDepth(ex))
        {
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' has a payload nested deeper than {MaxPayloadDepth} levels.", ex);
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(utf8, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = StoredJson.MaxDepth });
        }
        catch (JsonException ex)
        {
            var validWithoutDuplicateCheck = false;
            try
            {
                JsonNode.Parse(utf8, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = true, MaxDepth = StoredJson.MaxDepth });
                validWithoutDuplicateCheck = true;
            }
            catch (JsonException)
            {
                // Too deep even to read, or malformed beyond what the serializer writes.
            }
            if (validWithoutDuplicateCheck)
            {
                throw new InvalidOperationException($"Aronia: the event type '{type.Name}' has a payload with a property given twice.", ex);
            }
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' has a payload nested deeper than {MaxPayloadDepth} levels.", ex);
        }
        if (node is not JsonObject obj)
        {
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' needs a payload that is a JSON object.");
        }
        if (Depth(obj) > MaxPayloadDepth)
        {
            throw new InvalidOperationException($"Aronia: the event type '{type.Name}' has a payload nested deeper than {MaxPayloadDepth} levels.");
        }
        return obj;
    }

    private static int Depth(JsonNode? root)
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
            if (depth > deepest)
            {
                deepest = depth;
            }
        }
        return deepest;
    }

    /// <summary>Whether the exception, or one it wraps, is System.Text.Json refusing to write past its maximum depth.</summary>
    private static bool IsDepth(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is JsonException or InvalidOperationException && (ex.Message.Contains("maximum allowed depth", StringComparison.Ordinal) || ex.Message.Contains("maximum configured depth", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The record of a registered event type that a module's endpoint, job or handler emits in the transaction it writes in,
    /// with the module's own source-generated JSON type info for the payload (native AOT).
    /// </summary>
    /// <param name="actor">
    /// The actor the event names: <see cref="Actor.ForCode(string, Access.AccessOptions, string?)"/> with the handler's name
    /// for a handler, and with <see cref="Actor.OriginOf(Operations.ActorRef?)"/> of <c>Run.Actor</c> for a job, so an
    /// event a handler or its job emits doesn't feed that handler's own loop.
    /// </param>
    public EventRecord Record<TPayload>(EventType type, Guid? entryId, Guid? changesetId, Actor actor, TPayload payload, JsonTypeInfo<TPayload> payloadInfo,
        DateTimeOffset at, IReadOnlyList<string>? cacheTags = null)
    {
        var description = Require(type);
        ArgumentNullException.ThrowIfNull(actor);
        var node = PreparePayload(type, payload, payloadInfo);
        return new EventRecord(Guid.CreateVersion7(at), description.Name, description.Retention, entryId, changesetId, actor.ToRef(), node, cacheTags ?? [], at);
    }

    /// <summary>
    /// Appends a registered event type's record in <paramref name="session"/>'s transaction: the method a module's endpoint,
    /// job or handler uses, in the transaction it writes in. A handler passes <c>Actor.ForCode(handlerName, access)</c>; a
    /// job passes <c>Actor.ForCode(context.Run.Job, access, Actor.OriginOf(context.Run.Actor))</c>, so events it emits
    /// don't feed the handler's own loop.
    /// </summary>
    public async ValueTask AppendAsync<TPayload>(IStorageSession session, EventType type, Guid? entryId, Guid? changesetId, Actor actor, TPayload payload,
        JsonTypeInfo<TPayload> payloadInfo, DateTimeOffset at, IReadOnlyList<string>? cacheTags = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await session.Events.AppendAsync([Record(type, entryId, changesetId, actor, payload, payloadInfo, at, cacheTags)], cancellationToken).ConfigureAwait(false);
    }
}
