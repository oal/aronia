using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// The steps <c>export --into</c> writes again for an exported entry: its create step, its set steps rewritten from
/// the plan's, and a synthetic set step for a locale the plan doesn't name. Host reads (the parent and tree order) are
/// resolved before <see cref="Build"/>; the shells hold the values the merge later fills in.
/// </summary>
internal static class PlanShells
{
    private static readonly HashSet<string> TargetNames = new(StringComparer.Ordinal) { "$key", "id", "path", "locale" };

    private static readonly HashSet<string> StepProperties = new(StringComparer.Ordinal)
    {
        "create", "set", "move", "delete", "unpublish", "key", "id", "site", "locale", "mode", "parent", "after", "before", "fields",
        "visibility", "publishedAt",
    };

    internal static bool IsTargetName(string name) => TargetNames.Contains(name);

    internal static bool IsKnownStepProperty(string name) => StepProperties.Contains(name);

    internal readonly record struct Input(
        string Id,
        PlanExport.Exported Entry,
        SchemaManifest Schema,
        Guid Namespace,
        IReadOnlyDictionary<string, string> KeyOf,
        IReadOnlyDictionary<string, JsonObject> Originals,
        IReadOnlyDictionary<string, List<JsonObject>> OriginalSetsByEntry,
        IReadOnlySet<string> Planned,
        bool ParentMatches,
        IReadOnlyDictionary<string, JsonNode>? KeptNeighbours,
        PlanRules? Rules = null);

    public static Unit Build(Input input)
    {
        var id = input.Id;
        var entry = input.Entry;
        var keyOf = input.KeyOf;
        var originals = input.Originals;
        var create = entry.Steps[0];
        var key = keyOf.GetValueOrDefault(id);
        var before = originals.GetValueOrDefault(id);
        var defaultLocale = PlanRules.DefaultLocale(input.Schema, entry.Site);
        var planWriters = new PlanWriters(input.Rules ?? new PlanRules(input.Schema), entry.Type, defaultLocale);
        var hasVariants = entry.Type.Fields.Any(f => f.Localized);
        var step = new JsonObject { ["create"] = create["create"]!.DeepClone() };
        if (key is not null)
        {
            step["key"] = key;
        }
        if (key is null || !string.Equals(DeterministicIds.Create(input.Namespace, key).ToString(), id, StringComparison.OrdinalIgnoreCase))
        {
            step["id"] = before?["id"]?.DeepClone() ?? id;
        }
        if (create["site"] is { } entrySite)
        {
            step["site"] = entrySite.DeepClone();
        }
        if ((string?)create["parent"] is { } parent)
        {
            // The plan's own way of naming the parent stays while it names the same page (a path is taken to).
            var named = before?["parent"];
            var same = input.ParentMatches;
            if (same && named is JsonObject path && path["path"] is not null)
            {
                step["parent"] = named.DeepClone();
            }
            else if (keyOf.TryGetValue(parent, out var parentKey))
            {
                var reference = new JsonObject { ["$key"] = parentKey };
                foreach (var (name, value) in same && named is JsonObject o ? o.Where(p => !IsTargetName(p.Key)) : [])
                {
                    reference[name] = value?.DeepClone();
                }
                step["parent"] = reference;
            }
            else
            {
                step["parent"] = same ? named!.DeepClone() : parent;
            }
        }
        // The plan's after and before stay where the tree still has the page there; else the order of the steps says it.
        foreach (var name in new[] { "after", "before" })
        {
            if (input.KeptNeighbours is { } keptNeighbours && keptNeighbours.TryGetValue(name, out var neighbour))
            {
                step[name] = neighbour.DeepClone();
            }
        }
        var localeChanged = false;
        if (before is not null)
        {
            var plannedLocale = before.TryGetPropertyValue("locale", out var plannedLocaleNode) ? PlanWriters.Text(plannedLocaleNode) : null;
            if (plannedLocale is not null)
            {
                step["locale"] = plannedLocaleNode!.DeepClone();
            }
            if (hasVariants)
            {
                var hostLocales = entry.Steps.Select(s => PlanWriters.Text(s["locale"])).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!hostLocales.Contains(PlanRules.LocaleOf(plannedLocale, defaultLocale)))
                {
                    var chosen = PlanWriters.Text(create["locale"]) ?? hostLocales.FirstOrDefault();
                    if (chosen is not null)
                    {
                        step["locale"] = chosen;
                        localeChanged = !string.Equals(chosen, PlanRules.LocaleOf(plannedLocale, defaultLocale), StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }
        else if (create["locale"] is { } hostLocale)
        {
            step["locale"] = hostLocale.DeepClone();
        }
        if (before?["mode"] is { } mode)
        {
            step["mode"] = mode.DeepClone();
        }
        if ((create["publishedAt"] ?? before?["publishedAt"]) is { } firstPublished)
        {
            step["publishedAt"] = firstPublished.DeepClone();
        }
        var createFields = before?["fields"] is JsonObject oldCreate ? (JsonObject)oldCreate.DeepClone() : new JsonObject();
        var createHadFields = before is null || before.ContainsKey("fields");
        step["fields"] = createFields;
        if (before?["visibility"] is not null)
        {
            step["visibility"] = before["visibility"]!.DeepClone();
        }
        step = KeepUnknown(step, before);
        createFields = step["fields"]!.AsObject();
        var createWriter = new PlanRules.Writer(createFields, PlanWriters.Text(step["locale"]), "create");
        var originalShells = new List<SetShell>();
        var originalWrites = originals.ContainsKey(id) && input.OriginalSetsByEntry.TryGetValue(id, out var originalForEntry) ? originalForEntry : [];
        foreach (var originalSet in originalWrites)
        {
            var setStep = new JsonObject
            {
                ["set"] = originalSet["set"]?.DeepClone() ?? (key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key }),
            };
            if (originalSet.TryGetPropertyValue("locale", out var setLocaleNode))
            {
                setStep["locale"] = setLocaleNode?.DeepClone();
            }
            if (originalSet["visibility"] is not null)
            {
                setStep["visibility"] = originalSet["visibility"]!.DeepClone();
            }
            var hadFields = originalSet.ContainsKey("fields");
            var setFields = originalSet["fields"] is JsonObject oldSet ? (JsonObject)oldSet.DeepClone() : new JsonObject();
            setStep["fields"] = setFields;
            setStep = KeepUnknown(setStep, originalSet);
            setFields = setStep["fields"]!.AsObject();
            var setLocale = PlanRules.LocaleOf(PlanWriters.Text(setStep["locale"]), defaultLocale);
            var setWriter = new PlanRules.Writer(setFields, PlanWriters.Text(setStep["locale"]), "set:" + setLocale);
            originalShells.Add(new SetShell(originalSet, setStep, setFields, setWriter, hadFields));
        }
        var createLocale = PlanRules.LocaleOf(PlanWriters.Text(step["locale"]), defaultLocale);
        var hostCreateFields = create["fields"] as JsonObject ?? new JsonObject();
        var hostCreateLocale = PlanRules.LocaleOf(PlanWriters.Text(create["locale"]), defaultLocale);
        var hostSets = entry.Steps.Skip(1).Where(s => PlanWriters.Text(s["locale"]) is not null).ToList();
        var existingLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { createLocale };
        foreach (var shell in originalShells)
        {
            existingLocales.Add(PlanRules.LocaleOf(PlanWriters.Text(shell.Step["locale"]), defaultLocale));
        }
        var synthetics = new List<SyntheticShell>();
        if (hasVariants)
        {
            foreach (var locale in new[] { hostCreateLocale }.Concat(hostSets.Select(s => PlanWriters.Text(s["locale"])!)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!existingLocales.Add(locale))
                {
                    continue;
                }
                var setFields = new JsonObject();
                var setStep = new JsonObject
                {
                    ["set"] = key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key },
                    ["locale"] = locale,
                    ["fields"] = setFields,
                };
                synthetics.Add(new SyntheticShell(setStep, setFields, new PlanRules.Writer(setFields, locale, "set:" + locale)));
            }
        }
        var hostValues = new List<PlanRules.FieldValue>();
        foreach (var (name, value) in hostCreateFields)
        {
            if (PlanRules.Current(entry.Type.Fields, name) is { } field)
            {
                hostValues.Add(new PlanRules.FieldValue(field, hasVariants && field.Localized ? hostCreateLocale : null, value));
            }
        }
        foreach (var hostSet in hostSets)
        {
            var locale = PlanWriters.Text(hostSet["locale"])!;
            foreach (var (name, value) in hostSet["fields"] as JsonObject ?? new JsonObject())
            {
                if (PlanRules.Current(entry.Type.Fields, name) is { Localized: true } field)
                {
                    hostValues.Add(new PlanRules.FieldValue(field, locale, value));
                }
            }
        }
        return new Unit
        {
            Id = id, Entry = entry, Key = key, Before = before, HostCreateStep = create, CreateStep = step,
            CreateFields = createFields, CreateHadFields = createHadFields, Types = planWriters,
            CreateLocale = createLocale, HostCreateLocale = hostCreateLocale, HostCreateFields = hostCreateFields,
            HostValues = hostValues, HasVariants = hasVariants, LocaleChanged = localeChanged,
            PlannedVisibility = input.Planned.Contains(id), CreateWriter = createWriter, OriginalSets = originalShells,
            Synthetics = synthetics,
        };
    }

    /// <summary>The properties of a plan's step this CLI doesn't know (a newer host's), carried to the step written again, each after the one it followed.</summary>
    internal static JsonObject KeepUnknown(JsonObject written, JsonObject? before)
    {
        if (before is null || before.All(p => IsKnownStepProperty(p.Key)))
        {
            return written;
        }
        var properties = written.ToList();
        var after = 0;
        foreach (var (name, value) in before)
        {
            var at = properties.FindIndex(p => p.Key == name);
            if (at >= 0)
            {
                after = at + 1;
            }
            else if (!IsKnownStepProperty(name))
            {
                properties.Insert(after++, KeyValuePair.Create(name, value));
            }
        }
        return new JsonObject(properties.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    }

    internal sealed class Unit
    {
        public required string Id { get; init; }
        public required PlanExport.Exported Entry { get; init; }
        public required string? Key { get; init; }
        public required JsonObject? Before { get; init; }
        public required JsonObject HostCreateStep { get; init; }
        public required JsonObject CreateStep { get; init; }
        public required JsonObject CreateFields { get; init; }
        public required bool CreateHadFields { get; init; }
        public required PlanWriters Types { get; init; }
        public required string CreateLocale { get; init; }
        public required string HostCreateLocale { get; init; }
        public required JsonObject HostCreateFields { get; init; }
        public required List<PlanRules.FieldValue> HostValues { get; init; }
        public required bool HasVariants { get; init; }
        public required bool LocaleChanged { get; init; }
        public required bool PlannedVisibility { get; init; }
        public required PlanRules.Writer CreateWriter { get; init; }
        public required List<SetShell> OriginalSets { get; init; }
        public required List<SyntheticShell> Synthetics { get; init; }
    }

    internal sealed record SetShell(JsonObject Original, JsonObject Step, JsonObject Fields, PlanRules.Writer Writer, bool HadFields);

    internal sealed record SyntheticShell(JsonObject Step, JsonObject Fields, PlanRules.Writer Writer);
}
