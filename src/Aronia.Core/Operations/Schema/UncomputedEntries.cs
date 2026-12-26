using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Operations.Schema;

/// <summary>
/// The published entries whose computed values a plan's getters throw on (#704), by type: which fields, how many entries and what
/// the first threw. It holds ids only, so it stays small however many entries fail.
/// </summary>
internal sealed class UncomputedEntries
{
    /// <summary>How many of the entries a step's description names.</summary>
    private const int Named = 5;

    private readonly Dictionary<string, (SortedSet<string> Fields, HashSet<Guid> Entries, Exception First)> _types = new(StringComparer.Ordinal);

    public bool IsEmpty => _types.Count == 0;

    public IReadOnlyCollection<string> Types => _types.Keys;

    /// <summary><see cref="ComputedValues.Projected"/>, noting what it would throw about and leaving the values null.</summary>
    public JsonObject? Project(OperationContext ctx, ContentTypeSchema type, JsonObject fields, Guid entry)
    {
        var values = ComputedValues.TryProject(ctx.Registry, type, fields, out var failure);
        if (failure is not null)
        {
            if (!_types.TryGetValue(type.Key, out var found))
            {
                _types[type.Key] = found = (new SortedSet<string>(StringComparer.Ordinal), [], failure.Exception);
            }
            found.Fields.UnionWith(failure.Fields);
            found.Entries.Add(entry);
        }
        return values;
    }

    /// <summary>The step, refused for a type's entries: the host that says so may be one that doesn't start, so the step says it all.</summary>
    public SchemaStep Refuse(SchemaStep step, string type)
    {
        var (fields, entries, first) = _types[type];
        var sorted = entries.Order().ToList();
        var more = sorted.Count > Named ? $" and {sorted.Count - Named} more" : "";
        return step with
        {
            Supported = false,
            Affected = [.. sorted.Take(SchemaAnalysis.Sample)],
            AffectedCount = sorted.Count,
            Description = $"{step.Description}: refused, '{type}' can't compute {string.Join(", ", fields.Select(f => $"'{f}'"))} of {sorted.Count} published " +
                $"{(sorted.Count == 1 ? "entry" : "entries")}: {string.Join(", ", sorted.Take(Named))}{more} (the first threw {first.GetType().Name}); " +
                "correct and publish them on a host with the model that is applied now, or make the getter handle the value",
            Thrown = $"'{type}' first threw {first.GetType().Name}: {first.Message.TrimEnd('.')}.",
        };
    }

    /// <summary>Whether a step is why a type's published documents are built again, or its pages routed again.</summary>
    public static bool Projects(SchemaStep step, ContentTypeSchema type, bool reroutes) => step.Actions.Any(a => a.Kind switch
    {
        SchemaActionKind.RebuildDocuments or SchemaActionKind.PruneField or SchemaActionKind.CreateVariants => a.Type == type.Key,
        SchemaActionKind.RerouteType => reroutes && a.Type == type.Key,
        SchemaActionKind.RerouteSite => reroutes && type.IsPage,
        _ => false,
    });
}
