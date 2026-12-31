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
/// <param name="Unresolved">Conflicted fields the shared draft has a marker on already: a value is to be decided there first, so the merge can't be used.</param>
/// <param name="UnresolvedMoved">Conflicted fields where the changeset's draft has a marker that holds another changeset's value: to be decided there first.</param>
public sealed record MergeOutcome(JsonObject Fields, IReadOnlyList<string> ChangedFields, JsonObject Bases, JsonArray Conflicts,
    IReadOnlyList<string> Taken, IReadOnlyList<string> Conflicted, IReadOnlyList<string> Unresolved, IReadOnlyList<string> UnresolvedMoved);

/// <summary>
/// Merges a changeset's draft of a part into its shared draft (docs/spec/03-content-model.md#three-kinds-of-state-per-part): both change fields over the same
/// published version, so a field that one of them changed is that one's, and a field that both changed to different values gets a conflict
/// marker. No marker that holds a changeset's value is dropped. Pure functions.
/// </summary>
public static class DraftMerge
{
    /// <param name="shared">The shared draft, with its view's values for the fields in <paramref name="decide"/>.</param>
    /// <param name="moved">The changeset's draft.</param>
    /// <param name="changeset">The changeset.</param>
    /// <param name="at">When.</param>
    /// <param name="decide">Fields a person decides also where only the changeset changed them (a matched list, whose items are the same in every language).</param>
    public static MergeOutcome Merge(DraftSide shared, DraftSide moved, Guid changeset, DateTimeOffset at, IReadOnlySet<string>? decide = null)
    {
        var fields = new JsonObject();
        foreach (var field in shared.ChangedFields)
        {
            fields[field] = shared.Fields[field]?.DeepClone();
        }
        var changed = shared.ChangedFields.ToList();
        var bases = (JsonObject)shared.Bases.DeepClone();
        var conflicts = (JsonArray)shared.Conflicts.DeepClone();
        var (taken, conflicted, unresolved, unresolvedMoved) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
        var marked = Conflicts.Fields(shared.Conflicts);
        var movedKept = Conflicts.Kept(moved.Conflicts);
        foreach (var field in moved.ChangedFields)
        {
            var same = JsonNode.DeepEquals(shared.Fields[field], moved.Fields[field]);
            if (!shared.ChangedFields.Contains(field))
            {
                changed.Add(field);
                bases[field] = moved.Bases[field]?.DeepClone();
                if (same || decide?.Contains(field) != true)
                {
                    taken.Add(field);
                    fields[field] = moved.Fields[field]?.DeepClone();
                    Carry(field, all: true);
                    continue;
                }
                fields[field] = shared.Fields[field]?.DeepClone();
            }
            if (same)
            {
                if (movedKept.Contains(field))
                {
                    if (marked.Contains(field) && !SameKept(shared.Conflicts, moved.Conflicts, field))
                    {
                        unresolved.Add(field);
                    }
                    else if (!marked.Contains(field))
                    {
                        conflicted.Add(field);
                        Carry(field, all: true);
                    }
                }
                continue;
            }
            conflicted.Add(field);
            if (marked.Contains(field))
            {
                unresolved.Add(field);
            }
            else if (movedKept.Contains(field))
            {
                unresolvedMoved.Add(field);
            }
            var marker = Conflicts.Marker(field, bases[field], null, moved.Fields[field], shared.Fields[field], at);
            marker[Conflicts.FromChangeset] = changeset.ToString();
            conflicts.Add((JsonNode)marker);
            Carry(field, all: false);
        }
        return new MergeOutcome(fields, changed, bases, conflicts, taken, conflicted, unresolved, unresolvedMoved);

        // The moved draft's own markers on a field: all of them, or only a publish's, which is decided after the changeset's value.
        void Carry(string field, bool all)
        {
            foreach (var marker in moved.Conflicts.OfType<JsonObject>().Where(m => (string?)m["field"] == field && (all || m[Conflicts.FromChangeset] is null)))
            {
                conflicts.Add(marker.DeepClone());
            }
        }
    }

    private static bool SameKept(JsonArray one, JsonArray other, string field) =>
        Conflicts.TryGetChangesetValue(one, field, out var a) && Conflicts.TryGetChangesetValue(other, field, out var b) && JsonNode.DeepEquals(a, b);
}
