using System.Text.Json.Serialization;
using Aronia.Json;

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
public sealed record EventTypeDescription(string Name, EventRetention Retention, DocumentSource Document, bool Entry, EventTypeLabel Label);

/// <summary>An event type's label in each language the admin speaks.</summary>
public sealed record EventTypeLabel(string En, string Nb);

/// <summary>
/// What each event type is about (docs/spec/10-platform.md#documents-in-deliveries-m18-b): the one place that says which
/// document a delivery of it carries, whether it is an entry event (where a webhook's <c>where</c> and <c>select</c> are
/// allowed) and how the admin and the CLI name it. A new event type gets a row here (a test fails otherwise).
/// </summary>
public static class EventCatalog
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

    /// <summary>Every event type Aronia writes, described, in <see cref="EventTypes.All"/>'s order.</summary>
    public static IReadOnlyList<EventTypeDescription> All { get; } =
    [
        .. EventTypes.All.Select(t => Rows.TryGetValue(t.Name, out var row)
            ? new EventTypeDescription(t.Name, t.Retention, row.Source, row.Entry, new EventTypeLabel(row.En, row.Nb))
            : throw new InvalidOperationException($"The event type {t.Name} has no row in EventCatalog.")),
    ];

    /// <summary>The document a delivery of an event type carries (none for a type Aronia doesn't write).</summary>
    public static DocumentSource SourceOf(string type) => Rows.TryGetValue(type, out var row) ? row.Source : DocumentSource.None;

    /// <summary>Whether an event type is about one entry (its events name it).</summary>
    public static bool IsEntryEvent(string type) => Rows.TryGetValue(type, out var row) && row.Entry;

    /// <summary>The known event types a webhook's pattern matches (exactly, by <c>prefix.*</c> or <c>*</c>).</summary>
    public static IReadOnlyList<string> Matching(string pattern) =>
        [.. EventTypes.All.Select(t => t.Name).Where(name => pattern == "*" || pattern == name
            || (pattern.EndsWith(".*", StringComparison.Ordinal) && name.StartsWith(pattern[..^1], StringComparison.Ordinal)))];
}
