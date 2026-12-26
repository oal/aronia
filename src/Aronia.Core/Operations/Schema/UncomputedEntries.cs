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
    /// <summary>How many of a type's entries a step's description names.</summary>
    private const int Named = 5;

    /// <summary>How many types have their entries named, and what their getter threw quoted.</summary>
    private const int NamedTypes = 5;

    /// <summary>How much of an exception's message is quoted.</summary>
    private const int Said = 200;

    private readonly Dictionary<string, (SortedSet<string> Fields, HashSet<Guid> Entries, Exception First)> _types = new(StringComparer.Ordinal);

    public bool IsEmpty => _types.Count == 0;

    public IReadOnlyCollection<string> Types => _types.Keys;

    /// <summary><see cref="ComputedValues.Projected"/>, noting what it would throw about and leaving the values null.</summary>
    public JsonObject? Project(OperationContext ctx, ContentTypeSchema type, JsonObject fields, Guid entry)
    {
        var values = ComputedValues.TryProject(ctx.Registry, type, fields, out var failure);
        if (failure is not null)
        {
            Note(type.Key, failure.Fields, entry, failure.Exception);
        }
        return values;
    }

    /// <summary>Counts an entry of a type whose getters for these fields threw.</summary>
    public void Note(string type, IEnumerable<string> fields, Guid entry, Exception thrown)
    {
        if (!_types.TryGetValue(type, out var found))
        {
            _types[type] = found = (new SortedSet<string>(StringComparer.Ordinal), [], thrown);
        }
        found.Fields.UnionWith(fields);
        found.Entries.Add(entry);
    }

    /// <summary>
    /// The step, refused for every one of these types' entries: the host that says so may be one that doesn't start, so the step says
    /// it all. It stays short however many fail: ids for the first few types, and what the first few threw, cut.
    /// </summary>
    public SchemaStep Refuse(SchemaStep step, IReadOnlyList<string> types)
    {
        var found = types.Select(t => (Type: t, _types[t].Fields, Entries: _types[t].Entries.Order().ToList(), _types[t].First)).ToList();
        var clauses = found.Select((f, i) =>
        {
            var text = $"'{f.Type}' can't compute {string.Join(", ", f.Fields.Select(k => $"'{k}'"))} of {f.Entries.Count} published {(f.Entries.Count == 1 ? "entry" : "entries")}";
            if (i >= NamedTypes)
            {
                return text;
            }
            var more = f.Entries.Count > Named ? $" and {f.Entries.Count - Named} more" : "";
            return $"{text}: {string.Join(", ", f.Entries.Take(Named))}{more} (the first threw {f.First.GetType().Name})";
        });
        // An entry is of one type. Each type has some of its own among those listed.
        var affected = found.SelectMany(f => f.Entries.Take(SchemaAnalysis.Sample).Select((id, rank) => (id, rank))).OrderBy(e => e.rank).Select(e => e.id);
        var thrown = string.Join(" ", found.Take(NamedTypes).Select(f => $"'{f.Type}' first threw {f.First.GetType().Name}: {Cut(f.First.Message)}."));
        // A step another check refused already keeps what it said.
        var refused = !step.Supported;
        return step with
        {
            Supported = false,
            Affected = [.. (refused ? affected.Union(step.Affected) : affected).Take(SchemaAnalysis.Sample)],
            AffectedCount = found.Sum(f => f.Entries.Count) + (refused ? step.AffectedCount ?? 0 : 0),
            Description = $"{step.Description}{(refused ? "; also " : ": refused, ")}{string.Join("; ", clauses)}; " +
                "correct and publish them on a host with the model that is applied now, or make the getter handle the value",
            Thrown = thrown,
        };
    }

    /// <summary>An exception's message as far as it is quoted, without its full stop. Never cut between the halves of a surrogate pair.</summary>
    public static string Cut(string message) =>
        (message.Length > Said ? message[..(char.IsHighSurrogate(message[Said - 1]) ? Said - 1 : Said)] + "…" : message).TrimEnd('.');

    /// <summary>Whether a step is why a type's published documents are built again, or its pages routed again.</summary>
    public static bool Projects(SchemaStep step, ContentTypeSchema type, bool reroutes) => step.Actions.Any(a => a.Kind switch
    {
        SchemaActionKind.RebuildDocuments or SchemaActionKind.PruneField or SchemaActionKind.CreateVariants => a.Type == type.Key,
        SchemaActionKind.RerouteType => reroutes && a.Type == type.Key,
        SchemaActionKind.RerouteSite => reroutes && type.IsPage,
        _ => false,
    });
}
