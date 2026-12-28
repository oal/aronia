using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>What rebasing a draft onto a new published version did.</summary>
/// <param name="ChangedFields">The draft's changed fields afterwards.</param>
/// <param name="Bases">The published version each remaining changed field is based on.</param>
/// <param name="Conflicts">The draft's conflict markers afterwards.</param>
/// <param name="Dropped">Fields dropped from the draft because the new published value equals the draft's.</param>
/// <param name="Conflicted">Fields that got a conflict marker: changed on both sides, to different values.</param>
/// <param name="ViewChanged">Fields whose value in the draft's view (its changed fields over what is published) changed.</param>
public sealed record RebaseOutcome(
    IReadOnlyList<string> ChangedFields,
    JsonObject Bases,
    JsonArray Conflicts,
    IReadOnlyList<string> Dropped,
    IReadOnlyList<string> Conflicted,
    IReadOnlyList<string> ViewChanged);

/// <summary>
/// Field-level merging of drafts with published changes (docs/spec/03-content-model.md#three-kinds-of-state-per-part).
/// A draft reads as its changed fields over what is published now, so a publish elsewhere shows up in every draft that
/// didn't touch the field. A field changed on both sides gets a conflict marker; identical values are never a conflict,
/// the field just leaves the draft. Merging is per top-level field: a component list is one field. Pure functions.
/// </summary>
public static class Conflicts
{
    /// <summary>
    /// The key of a marker that names a changeset: its <c>theirs</c> is that changeset's value, not the published one, from an entry's
    /// drafts moved out of it (<see cref="DraftMerge"/>).
    /// </summary>
    public const string FromChangeset = "changeset";

    /// <summary>The changeset's value a field's marker holds, when its other side is a changeset's; false for one a publish made.</summary>
    public static bool TryGetChangesetValue(JsonArray markers, string field, out JsonNode? value)
    {
        var marker = markers.OfType<JsonObject>().LastOrDefault(m => (string?)m["field"] == field && m[FromChangeset] is not null);
        value = marker?["theirs"];
        return marker is not null;
    }

    /// <summary>The fields that have a conflict marker.</summary>
    public static IReadOnlyList<string> Fields(JsonArray markers) =>
        [.. markers.OfType<JsonObject>().Select(m => (string?)m["field"]).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// A conflict marker: the field, the published version the draft's value was based on, the version that changed it
    /// since, the published value now (<c>theirs</c>) and the draft's (<c>mine</c>).
    /// </summary>
    public static JsonObject Marker(string field, JsonNode? baseVersion, Guid? published, JsonNode? theirs, JsonNode? mine, DateTimeOffset at) => new()
    {
        ["field"] = field,
        ["base"] = baseVersion?.DeepClone(),
        ["published"] = published?.ToString(),
        ["theirs"] = theirs?.DeepClone(),
        ["mine"] = mine?.DeepClone(),
        ["at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>The markers, without those on <paramref name="fields"/>.</summary>
    public static JsonArray Without(JsonArray markers, IEnumerable<string> fields)
    {
        var drop = fields.ToHashSet(StringComparer.Ordinal);
        return new JsonArray([.. markers.OfType<JsonObject>().Where(m => (string?)m["field"] is not { } f || !drop.Contains(f)).Select(m => (JsonNode)m.DeepClone())]);
    }

    /// <summary>The markers on fields the draft still changes; a field that left the draft can't be in conflict.</summary>
    public static JsonArray OnlyChanged(JsonArray markers, IEnumerable<string> changed)
    {
        var keep = changed.ToHashSet(StringComparer.Ordinal);
        return new JsonArray([.. markers.OfType<JsonObject>().Where(m => (string?)m["field"] is { } f && keep.Contains(f)).Select(m => (JsonNode)m.DeepClone())]);
    }

    /// <summary>
    /// Rebases a draft from <paramref name="oldBase"/> to <paramref name="newBase"/> (both in the part's shape): a
    /// changed field whose new published value equals the draft's leaves the draft; one the publish changed to
    /// something else gets a conflict marker. Fields the running schema doesn't know are carried as they are.
    /// </summary>
    public static RebaseOutcome Rebase(
        IFieldSet schema, JsonObject draftFields, IReadOnlyList<string> changedFields, JsonObject bases, JsonArray markers,
        JsonObject oldBase, JsonObject newBase, Guid? newVersion, DateTimeOffset at)
    {
        var changed = new List<string>();
        var newBases = new JsonObject();
        var conflicts = (JsonArray)markers.DeepClone();
        var dropped = new List<string>();
        var conflicted = new List<string>();
        foreach (var field in changedFields)
        {
            if (schema.FindField(field) is null)
            {
                changed.Add(field);
                newBases[field] = bases[field]?.DeepClone();
                continue;
            }
            if (JsonNode.DeepEquals(draftFields[field], newBase[field]))
            {
                dropped.Add(field);
                conflicts = Without(conflicts, [field]);
                continue;
            }
            changed.Add(field);
            newBases[field] = bases[field]?.DeepClone();
            if (!JsonNode.DeepEquals(oldBase[field], newBase[field]))
            {
                conflicts = Without(conflicts, [field]);
                conflicts.Add((JsonNode)Marker(field, bases[field], newVersion, newBase[field], draftFields[field], at));
                conflicted.Add(field);
            }
        }

        var oldView = Drafts.Overlay(oldBase, draftFields, changedFields.Where(f => schema.FindField(f) is not null));
        var newView = Drafts.Overlay(newBase, draftFields, changed.Where(f => schema.FindField(f) is not null));
        var viewChanged = schema.Fields.Where(f => !JsonNode.DeepEquals(oldView[f.Key], newView[f.Key])).Select(f => f.Key).ToList();
        return new RebaseOutcome(changed, newBases, OnlyChanged(conflicts, changed), dropped, conflicted, viewChanged);
    }

    internal static string Describe(JsonNode? value) => value is null ? "null" : value.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}
