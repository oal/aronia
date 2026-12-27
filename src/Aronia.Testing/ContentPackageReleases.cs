using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Testing;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): a test model
/// that includes only the package keeps the current manifest, and its committed copy from the latest release is the
/// baseline. The check plans the two manifests with <see cref="SchemaPlanner"/> and reports unsupported, destructive,
/// required, singleton and narrowing changes, plus a new required field without a default. Destructive pruning of what
/// the released manifest had already retired is allowed, as is narrowing caused only by removing retired component types.
/// </summary>
public static class ContentPackageReleases
{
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
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in SchemaPlanner.Plan(released, current).Steps)
        {
            if (step.Kind == SchemaStepKind.Prune && step.Destructive && RetiredIn(released, current, step))
            {
                continue;
            }
            if (!step.Supported)
            {
                differences.Add($"{Where(step)}: unsupported change. {step.Description} Keep the released shape, or add a new field or type and migrate the content at the site.");
                Cover(step, reported);
                continue;
            }
            if (step.Destructive)
            {
                differences.Add($"{Where(step)}: destructive change. {step.Description} If the break is intended, move the baseline by hand and say so in the package's release notes.");
                Cover(step, reported);
                continue;
            }
            if (step.Kind == SchemaStepKind.Require)
            {
                differences.Add($"{Where(step)}: required change. {step.Description} Keep the field optional, or add a new field with a default and retire this one.");
                Cover(step, reported);
                continue;
            }
            if (step.Actions.Any(a => a.Kind == SchemaActionKind.SetSingletonKeys))
            {
                differences.Add($"{Where(step)}: singleton change. {step.Description} Keep the type an entry type, or add a new singleton type and move the content at the site.");
            }
        }
        ReportNarrowing(released, current, differences, reported);
        ReportNewRequiredFields(released, current, differences, MatchObjects(released, current));
        return differences;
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
            if (step.Field is { } fieldKey)
            {
                var field = type.FindField(fieldKey) ?? type.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(fieldKey, StringComparer.Ordinal));
                return field?.Retired == true;
            }
            return type.Retired;
        }
        if (step.Object is { } objectName && step.Field is { } objectField)
        {
            return released.Objects.FirstOrDefault(o => o.Name == objectName)?.FindField(objectField)?.Retired == true;
        }
        return false;
    }

    /// <summary>Marks the entity a reported step already names, so the narrowing comparison doesn't repeat it.</summary>
    private static void Cover(SchemaStep step, HashSet<string> reported)
    {
        if (step.Type is { } type)
        {
            reported.Add($"T:{type}");
            if (step.Field is { } field)
            {
                reported.Add($"T:{type}:{field}");
            }
        }
        if (step.Object is { } obj)
        {
            reported.Add($"O:{obj}");
            if (step.Field is { } field)
            {
                reported.Add($"O:{obj}:{field}");
            }
        }
    }

    private static bool Covered(HashSet<string> reported, string kind, string currentSet, string releasedSet, string currentField, string releasedField) =>
        reported.Contains($"{kind}:{currentSet}") || reported.Contains($"{kind}:{releasedSet}") ||
        reported.Contains($"{kind}:{currentSet}:{currentField}") || reported.Contains($"{kind}:{currentSet}:{releasedField}") ||
        reported.Contains($"{kind}:{releasedSet}:{currentField}") || reported.Contains($"{kind}:{releasedSet}:{releasedField}");

    private static ContentTypeSchema? EarlierType(ContentSchema released, ContentSchema current, ContentTypeSchema type) =>
        released.FindType(type.Key)
        ?? type.RenamedFrom.Where(k => current.FindType(k) is null).Select(released.FindType).FirstOrDefault(t => t is not null);

    private static FieldSchema? EarlierField(IFieldSet currentSet, IFieldSet releasedSet, FieldSchema field) =>
        releasedSet.FindField(field.Key)
        ?? field.RenamedFrom.Where(k => currentSet.FindField(k) is null).Select(releasedSet.FindField).FirstOrDefault(f => f is not null);

    /// <summary>
    /// The current plain object classes paired with the released ones their values come from: through the fields that
    /// hold them, following renamed types and fields, else the same name.
    /// </summary>
    private static Dictionary<ObjectSchema, ObjectSchema> MatchObjects(ContentSchema released, ContentSchema current)
    {
        var matches = new Dictionary<ObjectSchema, ObjectSchema>();
        var pending = new Queue<(IFieldSet Current, IFieldSet Released)>();
        void Add(ObjectSchema? now, ObjectSchema? earlier)
        {
            if (now is null || earlier is null || matches.ContainsKey(now))
            {
                return;
            }
            matches[now] = earlier;
            pending.Enqueue((now, earlier));
        }
        void LinkFields(IFieldSet now, IFieldSet earlier)
        {
            foreach (var field in now.Fields)
            {
                if (EarlierField(now, earlier, field) is { } oldField)
                {
                    Add(field.Object, oldField.Object);
                }
            }
        }
        foreach (var type in current.Types)
        {
            if (EarlierType(released, current, type) is { } oldType)
            {
                LinkFields(type, oldType);
            }
        }
        foreach (var obj in current.Objects)
        {
            if (!matches.ContainsKey(obj) && released.Objects.FirstOrDefault(o => o.Name == obj.Name) is { } sameName)
            {
                Add(obj, sameName);
            }
        }
        while (pending.TryDequeue(out var pair))
        {
            LinkFields(pair.Current, pair.Released);
        }
        return matches;
    }

    private static void ReportNarrowing(ContentSchema released, ContentSchema current, List<string> differences, HashSet<string> reported)
    {
        foreach (var type in current.Types)
        {
            if (EarlierType(released, current, type) is not { } oldType ||
                reported.Contains($"T:{type.Key}") || reported.Contains($"T:{oldType.Key}"))
            {
                continue;
            }
            foreach (var field in type.Fields)
            {
                if (EarlierField(type, oldType, field) is not { } oldField ||
                    Covered(reported, "T", type.Key, oldType.Key, field.Key, oldField.Key) ||
                    Narrowing(oldField, field, released, current) is not { } narrowing)
                {
                    continue;
                }
                differences.Add($"field '{type.Key}.{field.Key}': narrowing change. {narrowing} Keep the released accepted values, or add a new field or type and migrate the content at the site; a renamed enum member needs [RenamedFrom] on its replacement.");
            }
        }
        foreach (var (obj, oldObj) in MatchObjects(released, current))
        {
            if (reported.Contains($"O:{obj.Name}") || reported.Contains($"O:{oldObj.Name}"))
            {
                continue;
            }
            foreach (var field in obj.Fields)
            {
                if (EarlierField(obj, oldObj, field) is not { } oldField ||
                    Covered(reported, "O", obj.Name, oldObj.Name, field.Key, oldField.Key) ||
                    Narrowing(oldField, field, released, current) is not { } narrowing)
                {
                    continue;
                }
                differences.Add($"field '{obj.Name}.{field.Key}': narrowing change. {narrowing} Keep the released accepted values, or add a new field or type and migrate the content at the site; a renamed enum member needs [RenamedFrom] on its replacement.");
            }
        }
    }

    /// <summary>What a field stops accepting, apart from changes already reported by an unsupported, destructive or required step.</summary>
    private static string? Narrowing(FieldSchema old, FieldSchema field, ContentSchema released, ContentSchema current)
    {
        var reasons = new List<string>();
        var acceptedComponents = field.Components.Select(k => current.FindTypeOrAlias(k)?.Key ?? k).ToHashSet(StringComparer.Ordinal);
        var stoppedComponents = old.Components
            .Where(k => released.FindType(k)?.Retired != true)
            .Where(k => !acceptedComponents.Contains(current.FindTypeOrAlias(k)?.Key ?? k))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (stoppedComponents.Count > 0)
        {
            reasons.Add($"It stops accepting the component type(s) {string.Join(", ", stoppedComponents)}.");
        }
        var acceptedTargets = field.Targets.Select(k => current.FindTypeOrAlias(k)?.Key ?? k).ToHashSet(StringComparer.Ordinal);
        var stoppedTargets = old.Targets
            .Where(k => released.FindType(k)?.Retired != true)
            .Where(k => !acceptedTargets.Contains(current.FindTypeOrAlias(k)?.Key ?? k))
            .Distinct(StringComparer.Ordinal)
            .ToList();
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
        if (old.Nullable && !field.Nullable)
        {
            reasons.Add("It no longer allows null.");
        }
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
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

    private static void ReportNewRequiredFields(ContentSchema released, ContentSchema current, List<string> differences, Dictionary<ObjectSchema, ObjectSchema> objects)
    {
        foreach (var type in current.Types)
        {
            var before = EarlierType(released, current, type);
            if (before is null)
            {
                continue;
            }
            foreach (var field in type.Fields)
            {
                if (EarlierField(type, before, field) is null && field.Manifest.Required && field.Manifest.Default is null)
                {
                    differences.Add($"field '{type.Key}.{field.Key}' is new and required without a default; give it a default or make it optional.");
                }
            }
        }
        foreach (var (obj, before) in objects)
        {
            foreach (var field in obj.Fields)
            {
                if (EarlierField(obj, before, field) is null && field.Manifest.Required && field.Manifest.Default is null)
                {
                    differences.Add($"field '{obj.Name}.{field.Key}' is new and required without a default; give it a default or make it optional.");
                }
            }
        }
    }
}
