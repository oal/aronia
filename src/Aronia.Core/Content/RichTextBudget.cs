using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// The rich-text node limit of one part (docs/spec/06-api.md#field-patches): every rich-text value a variant or the
/// invariant part holds counts against <c>Aronia:RichText:MaxNodes</c> together, whether it is a top-level field, a field
/// of a component or a plain object, a component embedded in rich text, or a Markdown directive's body. A node is the
/// document itself or any node in a <c>content</c> list. A write may not leave a part with more nodes than the limit, or
/// than it had before the write when that was more (a part already over a lowered limit can be edited, but not grow).
/// </summary>
/// <remarks>
/// A write's values are normalised against what is left once the part's kept values are counted (<see cref="Remaining"/>),
/// so the value that runs out of nodes is the one refused, before it is copied, and Markdown stops converting there. The
/// part as written is counted again afterwards (<see cref="Check"/>), which also covers overlapping patch paths.
/// </remarks>
public sealed class RichTextBudget
{
    /// <param name="limit">The host's limit (<see cref="RichTextOptions.MaxNodes"/>).</param>
    /// <param name="had">The nodes the part had before the write.</param>
    public RichTextBudget(int limit, long had = 0)
    {
        Limit = limit;
        _kept = had;
        _had = had;
    }

    /// <summary>
    /// The budget of a part whose patch replaces some fields whole: <paramref name="kept"/> nodes are in the others, and
    /// <paramref name="replaced"/> counts those in the replaced ones. It is only asked when the limit alone doesn't decide
    /// (<see cref="Certain"/>), since counting goes through every node of the stored documents.
    /// </summary>
    internal RichTextBudget(int limit, long kept, Func<long> replaced)
    {
        Limit = limit;
        _kept = kept;
        _replaced = replaced;
    }

    /// <summary>The nodes in what the write keeps, as far as it was known when the budget was made.</summary>
    private readonly long _kept;
    private readonly Func<long>? _replaced;
    private long? _had;

    /// <summary>The nodes given back by values the write replaces, less those its new values took.</summary>
    private long _released;

    /// <summary>The host's limit.</summary>
    public int Limit { get; }

    /// <summary>The nodes the part had before the write.</summary>
    public long Had => _had ??= _kept + _replaced!();

    /// <summary>The most nodes the part may have after the write: the limit, or what it had when that was more.</summary>
    public long Allowed => Math.Max(Limit, Had);

    /// <summary>The nodes the values normalised from here on may still hold.</summary>
    public long Remaining => Allowed - _kept + _released;

    /// <summary>The nodes that remain whatever the part had before: what fits in them needs no count of the stored values.</summary>
    internal long Certain => _had is null ? Limit - _kept + _released : Remaining;

    /// <summary>Gives back the nodes of a value the write replaces.</summary>
    internal void Release(long nodes) => _released += nodes;

    /// <summary>Takes a value's nodes, or refuses it at its pointer when they don't fit.</summary>
    internal void Take(string fieldKey, string pointer, long nodes)
    {
        if (nodes > Certain && nodes > Remaining)
        {
            throw Exceeded(fieldKey, pointer);
        }
        _released -= nodes;
    }

    /// <summary>The refusal of a value that takes the part past <see cref="Allowed"/>: <c>validation</c>/<c>fieldInvalid</c> at its pointer.</summary>
    internal ProblemException Exceeded(string fieldKey, string pointer) =>
        Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
            Allowed > Limit
                ? $"'{fieldKey}' would grow its part's rich text past the {Had:N0} nodes it has, which is already more than the limit of {Limit:N0}."
                : $"'{fieldKey}' would take its part's rich text past {Limit:N0} nodes, the most one part (a variant, or the invariant part) holds across all its rich-text values, components included.",
            "Split the content over more entries, or simplify it (fewer, longer paragraphs).",
            [new ProblemError(pointer, "fieldInvalid", Message(fieldKey, Allowed))]);

    /// <summary>The message of a value that takes its part past <paramref name="allowed"/> nodes.</summary>
    internal static string Message(string fieldKey, long allowed) => $"'{fieldKey}' takes its part past {allowed:N0} rich-text nodes";

    /// <summary>
    /// After the write: refuses the part as written (<paramref name="values"/>) when it has more than
    /// <see cref="Allowed"/> nodes, at the rich-text value where the count passes it (fields in schema order).
    /// </summary>
    internal void Check(ContentSchema schema, IFieldSet part, JsonObject values)
    {
        var (nodes, field, pointer) = Count(schema, part, values, _had is null ? Limit : Allowed);
        if (nodes > Limit && _had is null)
        {
            (nodes, field, pointer) = Count(schema, part, values, Allowed);
        }
        if (nodes > Limit && nodes > Allowed)
        {
            throw Exceeded(field!, pointer!);
        }
    }

    /// <summary>
    /// Counts the rich-text nodes of a field set's values (a part's, a component's or an object's), walking without
    /// recursion. Stops as soon as the count passes <paramref name="over"/>, with the key and pointer of the rich-text value
    /// it passed in.
    /// </summary>
    public static (long Nodes, string? Field, string? Pointer) Count(ContentSchema schema, IFieldSet set, JsonObject values, long over = long.MaxValue, string pointer = "/fields") =>
        Walk(schema, new Work(set, null, values, pointer, false), over);

    /// <summary>The nodes in the values of a field set's fields that <paramref name="counts"/> takes.</summary>
    internal static long CountFields(ContentSchema schema, IFieldSet set, JsonObject values, Func<FieldSchema, bool> counts)
    {
        long nodes = 0;
        foreach (var field in set.Fields)
        {
            if (HoldsRichText(field) && counts(field) && values[field.Key] is { } value)
            {
                nodes += CountValue(schema, field, value, item: false);
            }
        }
        return nodes;
    }

    /// <summary>The rich-text nodes of one field's value, or of one component of a component list (<paramref name="item"/>).</summary>
    internal static long CountValue(ContentSchema schema, FieldSchema field, JsonNode? value, bool item) =>
        Walk(schema, new Work(null, field, value, "", item), long.MaxValue).Nodes;

    private readonly record struct Work(IFieldSet? Set, FieldSchema? Field, JsonNode? Value, string Pointer, bool Item);

    /// <summary>Whether a value of the field can hold rich text at any depth: writing one that can't leaves its part's node count as it was.</summary>
    internal static bool CanHold(FieldSchema field) => field.HoldsAny(f => f.Kind is FieldKind.RichText or FieldKind.Component or FieldKind.Components);

    private static bool HoldsRichText(FieldSchema field) =>
        field.Kind is FieldKind.RichText or FieldKind.Component or FieldKind.Components or FieldKind.Object or FieldKind.Objects;

    private static (long Nodes, string? Field, string? Pointer) Walk(ContentSchema schema, Work start, long over)
    {
        long nodes = 0;
        var pending = new Stack<Work>();
        var document = new Stack<JsonObject>();
        pending.Push(start);
        while (pending.TryPop(out var work))
        {
            if (work.Value is null)
            {
                continue;
            }
            if (work.Set is { } set)
            {
                if (work.Value is JsonObject values)
                {
                    for (var i = set.Fields.Count - 1; i >= 0; i--)
                    {
                        var inner = set.Fields[i];
                        if (HoldsRichText(inner) && values[inner.Key] is { } value)
                        {
                            pending.Push(new Work(null, inner, value, work.Pointer + "/" + inner.Key, false));
                        }
                    }
                }
                continue;
            }
            var field = work.Field!;
            switch (field.Kind)
            {
                case FieldKind.RichText when work.Value is JsonObject root:
                {
                    nodes++;
                    document.Push(root);
                    while (document.TryPop(out var node))
                    {
                        if (node["content"] is JsonArray content)
                        {
                            nodes += content.Count;
                            // By index: a foreach over a JsonArray boxes its enumerator, once for every node with content.
                            for (var i = 0; i < content.Count; i++)
                            {
                                if (content[i] is JsonObject childNode)
                                {
                                    document.Push(childNode);
                                }
                            }
                        }
                    }
                    if (nodes > over)
                    {
                        return (nodes, field.Key, work.Pointer);
                    }
                    // Components embedded at the document's top level hold rich text of their own.
                    if (root["content"] is JsonArray blocks)
                    {
                        for (var i = blocks.Count - 1; i >= 0; i--)
                        {
                            if (blocks[i] is JsonObject block && (string?)block["type"] == "component" && block["attrs"] is JsonObject attrs && attrs["ref"] is null
                                && attrs["componentType"] is JsonValue type && type.TryGetValue<string>(out var typeKey) && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
                            {
                                pending.Push(new Work(componentType, null, attrs["fields"], $"{work.Pointer}/content/{i}/attrs/fields", false));
                            }
                        }
                    }
                    break;
                }
                case FieldKind.Component:
                    PushComponent(work.Value, work.Pointer);
                    break;
                case FieldKind.Components when work.Item:
                    PushComponent(work.Value, work.Pointer);
                    break;
                case FieldKind.Components when work.Value is JsonArray items:
                    for (var i = items.Count - 1; i >= 0; i--)
                    {
                        pending.Push(new Work(null, field, items[i], $"{work.Pointer}/{i}", true));
                    }
                    break;
                case FieldKind.Object when field.Object is { } objectSchema:
                    pending.Push(new Work(objectSchema, null, work.Value, work.Pointer, false));
                    break;
                case FieldKind.Objects when field.Object is { } objectSchema && work.Value is JsonArray items:
                    for (var i = items.Count - 1; i >= 0; i--)
                    {
                        pending.Push(new Work(objectSchema, null, (items[i] as JsonObject)?["fields"], $"{work.Pointer}/{i}/fields", false));
                    }
                    break;
            }
        }
        return (nodes, null, null);

        void PushComponent(JsonNode value, string pointer)
        {
            // A shared component's fields are its own entry's.
            if (value is JsonObject item && item["ref"] is null && item["type"] is JsonValue type && type.TryGetValue<string>(out var typeKey) && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
            {
                pending.Push(new Work(componentType, null, item["fields"], pointer + "/fields", false));
            }
        }
    }
}
