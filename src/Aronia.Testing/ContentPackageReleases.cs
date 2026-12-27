using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Testing;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): a test model
/// that includes only the package keeps the current manifest, and its committed copy from the latest release is the
/// baseline. The check plans the two manifests with <see cref="SchemaPlanner"/> and reports unsupported, destructive,
/// required, singleton and narrowing steps, plus a new required field without a default. Destructive pruning of what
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
        foreach (var step in SchemaPlanner.Plan(released, current).Steps)
        {
            if (step.Kind == SchemaStepKind.Prune && step.Destructive && RetiredIn(released, current, step))
            {
                continue;
            }
            if (!step.Supported)
            {
                differences.Add($"{Where(step)}: unsupported change. {step.Description} Keep the released shape, or add a new field or type and migrate the content at the site.");
                continue;
            }
            if (step.Destructive)
            {
                differences.Add($"{Where(step)}: destructive change. {step.Description} If the break is intended, move the baseline by hand and say so in the package's release notes.");
                continue;
            }
            if (step.Kind == SchemaStepKind.Require)
            {
                differences.Add($"{Where(step)}: required change. {step.Description} Keep the field optional, or add a new field with a default and retire this one.");
                continue;
            }
            if (step.Actions.Any(a => a.Kind == SchemaActionKind.SetSingletonKeys))
            {
                differences.Add($"{Where(step)}: singleton change. {step.Description} Keep the type an entry type, or add a new singleton type and move the content at the site.");
                continue;
            }
            if (!step.ConsumerSafe && step.Kind != SchemaStepKind.Rename && !OnlyRetiredAllowedTypesStopped(step, released))
            {
                differences.Add($"{Where(step)}: narrowing change. {step.Description} Keep the released accepted values, or add a new field or type and migrate the content at the site; a renamed enum member needs [RenamedFrom] on its replacement.");
            }
        }
        ReportNewRequiredFields(released, current, differences);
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

    private static bool OnlyRetiredAllowedTypesStopped(SchemaStep step, ContentSchema released) =>
        step.StoppedAllowing.Length > 0 &&
        step.StoppedAllowing.Split(", ", StringSplitOptions.RemoveEmptyEntries).All(type => released.FindType(type)?.Retired == true);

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
        foreach (var type in current.Types)
        {
            var before = released.FindType(type.Key)
                ?? type.RenamedFrom.Select(released.FindType).FirstOrDefault(t => t is not null);
            if (before is null)
            {
                continue;
            }
            foreach (var field in type.Fields)
            {
                var old = before.FindField(field.Key)
                    ?? field.RenamedFrom.Select(before.FindField).FirstOrDefault(f => f is not null);
                if (old is null && field.Manifest.Required && field.Manifest.Default is null)
                {
                    differences.Add($"field '{type.Key}.{field.Key}' is new and required without a default; give it a default or make it optional.");
                }
            }
        }
    }
}
