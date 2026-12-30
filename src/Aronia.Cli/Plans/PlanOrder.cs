using System.Text.Json.Nodes;

namespace Aronia.Cli.Plans;

/// <summary>
/// The order of <c>export --into</c>'s steps, apart from the host reads and value merging: a sequence item is an
/// exported entry's id (a string) or a <see cref="JsonObject"/> step. Every step keeps its place before merging; only
/// siblings' create steps swap to the tree's order, new synthetic set steps stand after their create step, and a set
/// step about an image only <c>$asset</c> values make moves right after the first step that makes it.
/// </summary>
internal static class PlanOrder
{
    /// <summary>
    /// The plan's steps in their order: an exported entry's create step becomes its id (with any synthetic set steps),
    /// its set steps become their shell, dropped moves and steps whose entry is gone are left out, and new entries go at
    /// the end.
    /// </summary>
    public static List<object> BuildSequence(
        IReadOnlyList<JsonObject> steps,
        IReadOnlySet<JsonObject> droppedMoves,
        IReadOnlySet<string> exported,
        IReadOnlySet<string> gone,
        IReadOnlyDictionary<string, JsonObject> originals,
        IReadOnlyDictionary<string, PlanShells.Unit> units,
        IReadOnlyDictionary<JsonObject, JsonObject> setForOriginal,
        IReadOnlyList<string> exportOrder,
        Func<JsonObject, string?> entryOf)
    {
        var sequence = new List<object>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            var entry = entryOf(step);
            if (droppedMoves.Contains(step))
            {
                continue;
            }
            if (step["create"] is not null && entry is not null && exported.Contains(entry))
            {
                if (placed.Add(entry))
                {
                    AddUnit(sequence, entry, units);
                }
                continue;
            }
            if (step["set"] is not null && entry is not null && exported.Contains(entry) && originals.ContainsKey(entry))
            {
                if (setForOriginal.TryGetValue(step, out var built))
                {
                    sequence.Add(built);
                }
                continue;
            }
            if (entry is not null && (step["create"] is not null || step["set"] is not null) && (exported.Contains(entry) || gone.Contains(entry)))
            {
                // Written again with its entry, or its entry is gone.
                continue;
            }
            sequence.Add(step);
        }
        foreach (var id in exportOrder.Where(placed.Add))
        {
            AddUnit(sequence, id, units);
        }
        return sequence;
    }

    private static void AddUnit(List<object> sequence, string id, IReadOnlyDictionary<string, PlanShells.Unit> units)
    {
        sequence.Add(id);
        if (units.TryGetValue(id, out var unit))
        {
            foreach (var synthetic in unit.Synthetics)
            {
                sequence.Add(synthetic.Step);
            }
        }
    }

    /// <summary>Siblings in the tree's order: their create steps swap places (a plan places the pages it creates in step order).</summary>
    public static void SwapSiblings(IList<object> sequence, IReadOnlyList<string> members, IReadOnlyList<string> treeOrder)
    {
        var slots = sequence.Select((item, index) => (item, index))
            .Where(p => p.item is string id && members.Contains(id, StringComparer.OrdinalIgnoreCase))
            .Select(p => p.index).ToList();
        for (var i = 0; i < slots.Count; i++)
        {
            sequence[slots[i]] = treeOrder[i];
        }
    }

    /// <summary>A new (synthetic) set step of an entry goes right after its create step, which may have moved with its siblings.</summary>
    public static void PositionSynthetics(IList<object> sequence, IReadOnlyCollection<PlanShells.Unit> units)
    {
        foreach (var unit in units)
        {
            foreach (var synthetic in unit.Synthetics)
            {
                sequence.Remove(synthetic.Step);
            }
        }
        foreach (var unit in units)
        {
            var at = -1;
            for (var i = 0; i < sequence.Count; i++)
            {
                if (sequence[i] is string id && string.Equals(id, unit.Id, StringComparison.OrdinalIgnoreCase))
                {
                    at = i;
                    break;
                }
            }
            if (at < 0)
            {
                continue;
            }
            var inserts = unit.Synthetics.Select(s => (object)s.Step).ToList();
            for (var i = 0; i < inserts.Count; i++)
            {
                sequence.Insert(at + 1 + i, inserts[i]);
            }
        }
    }

    /// <summary>
    /// Moves a set step about an image that stands before the first step that makes it to right after that step, so
    /// that the image writers are in the order applying the plan gives them.
    /// </summary>
    public static async Task MoveEarlyImageSetsAsync(
        IList<object> sequence,
        IReadOnlyDictionary<string, JsonObject> originals,
        Func<JsonObject, string?> imageOfStep,
        Func<object, string, Task<bool>> makes)
    {
        var aboutSteps = sequence.OfType<JsonObject>().Where(step => imageOfStep(step) is not null).ToList();
        for (var aboutIndex = aboutSteps.Count - 1; aboutIndex >= 0; aboutIndex--)
        {
            var step = aboutSteps[aboutIndex];
            var asset = imageOfStep(step)!;
            if (originals.ContainsKey(asset))
            {
                // An image with a create step of its own exists before the plan's first step; its set steps stay.
                continue;
            }
            await MoveAfterFirstMakerAsync(sequence, step, asset, makes).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A set step about an image nothing makes or names any more goes; one that stands before the first step that
    /// makes the image moves right after that step. Steps already after it keep their place, and moved steps keep their
    /// order among themselves (they are handled from last to first). Returns the removed steps in the order they were
    /// removed so the caller can warn about them.
    /// </summary>
    public static async Task<List<(JsonObject Step, string Asset)>> RemoveOrMoveImageSetsAsync(
        IList<object> sequence,
        IReadOnlySet<string> named,
        IReadOnlyDictionary<string, JsonObject> originals,
        Func<JsonObject, string?> imageOfStep,
        Func<object, string, Task<bool>> makes)
    {
        var removed = new List<(JsonObject Step, string Asset)>();
        var aboutSteps = sequence.OfType<JsonObject>().Where(step => imageOfStep(step) is not null).ToList();
        for (var aboutIndex = aboutSteps.Count - 1; aboutIndex >= 0; aboutIndex--)
        {
            var step = aboutSteps[aboutIndex];
            var asset = imageOfStep(step)!;
            if (!named.Contains(asset))
            {
                sequence.Remove(step);
                removed.Add((step, asset));
                continue;
            }
            if (originals.ContainsKey(asset))
            {
                // An image with a create step of its own exists before the plan's first step; its set steps stay.
                continue;
            }
            await MoveAfterFirstMakerAsync(sequence, step, asset, makes).ConfigureAwait(false);
        }
        return removed;
    }

    private static async Task MoveAfterFirstMakerAsync(IList<object> sequence, object step, string asset, Func<object, string, Task<bool>> makes)
    {
        var at = sequence.IndexOf(step);
        var firstMaker = -1;
        for (var i = 0; i < sequence.Count; i++)
        {
            if (await makes(sequence[i], asset).ConfigureAwait(false))
            {
                firstMaker = i;
                break;
            }
        }
        if (firstMaker >= 0 && at < firstMaker)
        {
            sequence.RemoveAt(at);
            sequence.Insert(firstMaker, step);
        }
    }
}
