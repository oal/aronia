using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>One side of a <see cref="DraftMerge"/>: a draft's values in its part's shape, the fields it changes, and what it says of them.</summary>
public sealed record DraftSide(JsonObject Fields, IReadOnlyList<string> ChangedFields, JsonObject Bases, JsonArray Conflicts)
{
    public static readonly DraftSide Nothing = new([], [], [], []);
}

/// <summary>A changeset's draft merged into the shared one.</summary>
/// <param name="Fields">The values of the merged draft's changed fields.</param>
/// <param name="ChangedFields">The fields the merged draft changes.</param>
/// <param name="Bases">The published version each changed field is based on.</param>
/// <param name="Conflicts">The merged draft's conflict markers.</param>
/// <param name="Taken">Fields only the changeset changed: the shared draft has its values now.</param>
/// <param name="Conflicted">Fields both changed, to different values: the shared draft keeps its value, and a marker holds the changeset's.</param>
/// <param name="Unresolved">Conflicted fields the shared draft has a marker on already. It can hold no second value, so the merge can't be used.</param>
public sealed record MergeOutcome(JsonObject Fields, IReadOnlyList<string> ChangedFields, JsonObject Bases, JsonArray Conflicts,
    IReadOnlyList<string> Taken, IReadOnlyList<string> Conflicted, IReadOnlyList<string> Unresolved);

/// <summary>
/// Merges a changeset's draft of a part into its shared draft (docs/spec/03-content-model.md#changesets): both change fields over the same
/// published version, so a field that one of them changed is that one's, and a field that both changed to different values gets a conflict
/// marker. Pure functions.
/// </summary>
public static class DraftMerge
{
    public static MergeOutcome Merge(DraftSide shared, DraftSide moved, Guid changeset, DateTimeOffset at)
    {
        var fields = new JsonObject();
        foreach (var field in shared.ChangedFields)
        {
            fields[field] = shared.Fields[field]?.DeepClone();
        }
        var changed = shared.ChangedFields.ToList();
        var bases = (JsonObject)shared.Bases.DeepClone();
        var conflicts = (JsonArray)shared.Conflicts.DeepClone();
        var (taken, conflicted, unresolved) = (new List<string>(), new List<string>(), new List<string>());
        foreach (var field in moved.ChangedFields)
        {
            if (!shared.ChangedFields.Contains(field))
            {
                taken.Add(field);
                changed.Add(field);
                fields[field] = moved.Fields[field]?.DeepClone();
                bases[field] = moved.Bases[field]?.DeepClone();
                foreach (var marker in moved.Conflicts.OfType<JsonObject>().Where(m => (string?)m["field"] == field))
                {
                    conflicts.Add(marker.DeepClone());
                }
            }
            else if (!JsonNode.DeepEquals(shared.Fields[field], moved.Fields[field]))
            {
                conflicted.Add(field);
                if (Conflicts.Fields(shared.Conflicts).Contains(field))
                {
                    unresolved.Add(field);
                }
                var marker = Conflicts.Marker(field, bases[field], null, moved.Fields[field], shared.Fields[field], at);
                marker[Conflicts.FromChangeset] = changeset.ToString();
                conflicts.Add((JsonNode)marker);
            }
        }
        return new MergeOutcome(fields, changed, bases, conflicts, taken, conflicted, unresolved);
    }
}
