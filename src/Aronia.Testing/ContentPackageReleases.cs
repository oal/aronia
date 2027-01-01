using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Testing;

/// <summary>
/// The release check for a content package (docs/spec/10-platform.md#writing-a-content-package): plan the released and
/// current manifests, report refused, destructive, required and singleton steps, then report narrowing and new required
/// fields. Dropping what the release marked retired and narrowing only by removing a retired type are allowed.
/// </summary>
public static class ContentPackageReleases
{
    private const string KeepNarrowed = "Keep the released accepted values, or add a new field or type and migrate the content at the site; a renamed enum member needs [RenamedFrom] on its replacement.";

    /// <summary>
    /// Compares the manifest of the latest release with the current one. Returns one text per difference; an empty list
    /// means the package only made changes a site's schema plan can apply safely. For a first release, commit the current
    /// manifest as the baseline; at a release, move the committed baseline by hand when a break is intended, and say so
    /// in the package's release notes.
    /// </summary>
    public static IReadOnlyList<string> Compare(string releasedManifestJson, string currentManifestJson)
    {
        if (string.IsNullOrWhiteSpace(releasedManifestJson))
        {
            throw new ArgumentException(
                "The released manifest is missing or empty. Commit the first release's manifest as the baseline, and copy the current manifest over it at each later release (or move it by hand for an intended break, and say so in the release notes).",
                nameof(releasedManifestJson));
        }
        if (string.IsNullOrWhiteSpace(currentManifestJson))
        {
            throw new ArgumentException("The current manifest is missing or empty.", nameof(currentManifestJson));
        }
        var released = ContentSchema.Parse(releasedManifestJson);
        var current = ContentSchema.Parse(currentManifestJson);
        // Different manifest texts with one hash are still two models (a hand-edited or generated test manifest): the
        // planner compares hashes first, so keep it from taking them for the same model.
        if (released.Hash == current.Hash && !string.Equals(releasedManifestJson, currentManifestJson, StringComparison.Ordinal))
        {
            var edited = JsonNode.Parse(currentManifestJson)!.AsObject();
            edited["hash"] = current.Hash + "-released";
            current = ContentSchema.Parse(edited.ToJsonString());
        }
        var differences = new List<string>();
        foreach (var step in SchemaPlanner.Plan(released, current).Steps)
        {
            if (step.Kind == SchemaStepKind.Prune && step.Destructive && RetiredIn(released, current, step))
            {
                continue;
            }
            if (!step.Supported)
            {
                Add(differences, $"{Where(step)}: unsupported change. {step.Description} Keep the released shape, or add a new field or type and migrate the content at the site.");
            }
            else if (step is { Check: SchemaCheck.MatchedList, UnsupportedHint: not null })
            {
                // Turning [Matched] or an item's [Invariant] on. A component type a matched list newly accepts has no hint: the package's own lists agree already.
                Add(differences, $"{Where(step)}: matched list change. {step.Description} A site whose languages differ can't start with this release until it has aligned them. If the break is intended, move the baseline by hand and say so in the package's release notes.");
            }
            else if (step.Destructive)
            {
                Add(differences, $"{Where(step)}: destructive change. {step.Description} If the break is intended, move the baseline by hand and say so in the package's release notes.");
            }
            else if (step.Kind == SchemaStepKind.Require)
            {
                Add(differences, $"{Where(step)}: required change. {step.Description} Keep the field optional, or add a new field with a default and retire this one.");
            }
            else if (step.Actions.Any(a => a.Kind == SchemaActionKind.SetSingletonKeys))
            {
                Add(differences, $"{Where(step)}: singleton change. {step.Description} Keep the type an entry type, or add a new singleton type and move the content at the site.");
            }
        }
        ReportNarrowing(released, current, differences);
        ReportNewRequiredFields(released, current, differences);
        return differences;
    }

    private static void Add(List<string> differences, string difference)
    {
        if (!differences.Contains(difference, StringComparer.Ordinal))
        {
            differences.Add(difference);
        }
    }

    /// <summary>Whether a prune step removes a field or type the released manifest had already marked retired.</summary>
    private static bool RetiredIn(ContentSchema released, ContentSchema current, SchemaStep step)
    {
        if (step.Type is { } typeKey)
        {
            var type = released.FindType(typeKey)
                ?? current.FindType(typeKey)?.RenamedFrom.Select(released.FindType).FirstOrDefault(t => t is not null);
            if (type is null)
            {
                return false;
            }
            return step.Field is { } fieldKey
                ? (type.FindField(fieldKey) ?? type.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(fieldKey, StringComparer.Ordinal)))?.Retired == true
                : type.Retired;
        }
        return step.Object is { } objectName && step.Field is { } objectField &&
            released.Objects.FirstOrDefault(o => o.Name == objectName)?.FindField(objectField)?.Retired == true;
    }

    private static void ReportNarrowing(ContentSchema released, ContentSchema current, List<string> differences)
    {
        foreach (var type in current.Types)
        {
            if (current.EarlierType(type, released) is not { } oldType)
            {
                continue;
            }
            foreach (var field in type.Fields)
            {
                if (type.EarlierField(field, oldType) is { } oldField && Narrowing(oldField, field, released, current) is { Count: > 0 } reasons)
                {
                    Add(differences, NarrowingText($"{type.Key}.{field.Key}", reasons));
                }
            }
        }
        foreach (var (obj, oldObjects) in current.EarlierObjects(released))
        {
            foreach (var field in obj.Fields)
            {
                var reasons = new List<string>();
                foreach (var oldObj in oldObjects)
                {
                    if (obj.EarlierField(field, oldObj) is not { } oldField)
                    {
                        continue;
                    }
                    foreach (var reason in Narrowing(oldField, field, released, current))
                    {
                        if (!reasons.Contains(reason, StringComparer.Ordinal))
                        {
                            reasons.Add(reason);
                        }
                    }
                }
                if (reasons.Count > 0)
                {
                    Add(differences, NarrowingText($"{obj.Name}.{field.Key}", reasons));
                }
            }
        }
    }

    private static string NarrowingText(string path, List<string> reasons) =>
        $"field '{path}': narrowing change. {string.Join(" ", reasons)} {KeepNarrowed}";

    private static List<string> Narrowing(FieldSchema old, FieldSchema field, ContentSchema released, ContentSchema current)
    {
        var reasons = new List<string>();
        var stoppedComponents = Stopped(old.Components, field.Components, released, current);
        if (stoppedComponents.Count > 0)
        {
            reasons.Add($"It stops accepting the component type(s) {string.Join(", ", stoppedComponents)}.");
        }
        var stoppedTargets = Stopped(old.Targets, field.Targets, released, current);
        if (stoppedTargets.Count > 0)
        {
            reasons.Add($"It stops accepting the reference target(s) {string.Join(", ", stoppedTargets)}.");
        }
        var beforeEnum = old.Item ?? old;
        var afterEnum = field.Item ?? field;
        if (beforeEnum.Kind == FieldKind.Enum && afterEnum.Kind == FieldKind.Enum)
        {
            var removedMembers = beforeEnum.EnumValues
                .Where(m => !afterEnum.EnumValues.Contains(m) && !(afterEnum.EnumRenames.TryGetValue(m, out var now) && afterEnum.EnumValues.Contains(now)))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (removedMembers.Count > 0)
            {
                reasons.Add($"It stops accepting the enum member(s) {string.Join(", ", removedMembers)}.");
            }
        }
        var becomesRequired = !old.Required && field.Required;
        if (!becomesRequired && old.Nullable && !field.Nullable)
        {
            reasons.Add("It no longer allows null.");
        }
        return reasons;
    }

    private static List<string> Stopped(IReadOnlyList<string> before, IReadOnlyList<string> after, ContentSchema released, ContentSchema current)
    {
        var accepted = after.Select(k => current.FindTypeOrAlias(k)?.Key ?? k).ToHashSet(StringComparer.Ordinal);
        return [.. before
            .Where(k => released.FindType(k)?.Retired != true && !accepted.Contains(current.FindTypeOrAlias(k)?.Key ?? k))
            .Distinct(StringComparer.Ordinal)];
    }

    private static string Where(SchemaStep step) =>
        step.Type is { } type && step.Field is { } field ? $"field '{type}.{field}'"
        : step.Type is { } plainType ? $"type '{plainType}'"
        : step.Object is { } obj && step.Field is { } objField ? $"field '{obj}.{objField}'"
        : step.Object is { } plainObject ? $"plain object '{plainObject}'"
        : step.Field is { } loneField ? $"field '{loneField}'"
        : step.Group is { } group ? $"visibility group '{group}'"
        : step.Site is { } site ? $"site '{site}'"
        : "model";

    private static void ReportNewRequiredFields(ContentSchema released, ContentSchema current, List<string> differences)
    {
        static bool NewRequired(IFieldSet set, FieldSchema field, IEnumerable<IFieldSet> before) =>
            before.Any(old => set.EarlierField(field, old) is null) && field.Manifest.Required && field.Manifest.Default is null;
        foreach (var type in current.Types)
        {
            if (current.EarlierType(type, released) is not { } oldType)
            {
                continue;
            }
            foreach (var field in type.Fields.Where(f => NewRequired(type, f, [oldType])))
            {
                Add(differences, $"field '{type.Key}.{field.Key}' is new and required without a default; give it a default or make it optional.");
            }
        }
        foreach (var (obj, oldObjects) in current.EarlierObjects(released))
        {
            foreach (var field in obj.Fields.Where(f => NewRequired(obj, f, oldObjects)))
            {
                Add(differences, $"field '{obj.Name}.{field.Key}' is new and required without a default; give it a default or make it optional.");
            }
        }
    }
}
