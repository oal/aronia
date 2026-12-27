using System.Text.Json.Serialization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;

namespace Aronia.Events;

[Operation("events.types", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.WebhooksManage],
    Summary = "List every event type: its retention class, the document a webhook delivery of it carries with include: document (published, draft or none), whether it is about an entry (where and select are allowed only on webhooks whose events all are), and its label in English and Norwegian.")]
[HttpEndpoint("GET", "events/types")]
[OperationExample("Every event type", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListEventTypes : IOperation<EventTypeList>;

/// <summary>Every event type Aronia writes, described.</summary>
public sealed record EventTypeList(IReadOnlyList<EventTypeDescription> Items);

internal sealed class ListEventTypesHandler(EventCatalog catalog) : IOperationHandler<ListEventTypes, EventTypeList>
{
    public ValueTask<EventTypeList> Handle(ListEventTypes op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new EventTypeList(catalog.All));
}
