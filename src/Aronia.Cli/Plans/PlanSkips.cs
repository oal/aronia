using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// <c>--skip-refused-files</c>: leaves out field values whose upload the host refused when their field is optional, with a
/// warning naming the step, the field and the file. A refused file in a required field (or anywhere the model can't name)
/// refuses the apply as before.
/// </summary>
internal static class PlanSkips
{
    /// <summary>
    /// Removes the optional fields that hold refused files from <paramref name="document"/>, returning a warning per removed
    /// field and file; null when a refused file is in a required field or a place it can't be left out, so the caller
    /// refuses the apply as before.
    /// </summary>
    public static async Task<IReadOnlyList<JsonObject>?> RemoveAsync(Connection connection, JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, CancellationToken cancellationToken)
    {
        var schema = await FieldValues.SchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        var changeset = PlanChangesetId(document);
        return await RemoveAsync(document, refused, schema, async (id, ct) =>
        {
            var input = new JsonObject { ["entry"] = id };
            if (changeset is { } changesetId)
            {
                input["changeset"] = changesetId.ToString();
            }
            try
            {
                var read = await Exec.RunAsync(connection, "entries.get", input, new ExecOptions(), ct).ConfigureAwait(false);
                return (string?)read.Data?["type"];
            }
            catch (CliProblemException e) when (e.Problem.Code is "not_found" or "usage")
            {
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<JsonObject>?> RemoveAsync(JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, SchemaManifest schema,
        Func<string, CancellationToken, Task<string?>> typeOfEntry, CancellationToken cancellationToken)
    {
        var byPath = refused.ToDictionary(f => f.Path, StringComparer.Ordinal);
        if (document["steps"] is not JsonArray steps)
        {
            return null;
        }
        var warnings = new List<JsonObject>();
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step || step["fields"] is not JsonObject fields || !ContainsRefused(fields, byPath))
            {
                continue;
            }
            var definitions = await StepFieldsAsync(schema, document, step, typeOfEntry, cancellationToken).ConfigureAwait(false);
            if (definitions is null || !VisitFields(schema, fields, definitions, $"/steps/{index}/fields", step, index, byPath, warnings))
            {
                return null;
            }
        }
        return ContainsRefused(document, byPath) ? null : warnings;
    }

    private static Guid? PlanChangesetId(JsonObject document) =>
        document["changeset"] is JsonObject changeset && Guid.TryParse((string?)changeset["id"], out var id) ? id : null;

    private static async Task<IReadOnlyList<ManifestField>?> StepFieldsAsync(SchemaManifest schema, JsonObject document, JsonObject step,
        Func<string, CancellationToken, Task<string?>> typeOfEntry, CancellationToken cancellationToken)
    {
        if ((string?)step["create"] is { } createType)
        {
            return TypeFields(schema, createType);
        }
        if (step["set"] is null)
        {
            return null;
        }
        var target = step["set"];
        var key = target is JsonObject keyed && (string?)keyed["$key"] is { } named ? named : null;
        var id = target switch
        {
            JsonObject o when (string?)o["id"] is { } explicitId => explicitId,
            JsonValue value when value.TryGetValue<string>(out var literal) => literal,
            _ => null,
        };
        var steps = document["steps"] as JsonArray;
        if (key is not null)
        {
            if (steps?.OfType<JsonObject>().FirstOrDefault(s => (string?)s["key"] == key && s["create"] is not null) is { } creator && (string?)creator["create"] is { } typeKey)
            {
                return TypeFields(schema, typeKey);
            }
            if (Guid.TryParse((string?)document["namespace"], out var namedNamespace))
            {
                id = DeterministicIds.Create(namedNamespace, key).ToString();
            }
        }
        else if (id is not null && steps is not null)
        {
            Guid? ns = Guid.TryParse((string?)document["namespace"], out var parsed) ? parsed : null;
            foreach (var candidate in steps.OfType<JsonObject>().Where(s => s["create"] is not null))
            {
                if (string.Equals((string?)candidate["id"], id, StringComparison.OrdinalIgnoreCase)
                    || (ns is { } space && (string?)candidate["key"] is { } candidateKey
                        && string.Equals(DeterministicIds.Create(space, candidateKey).ToString(), id, StringComparison.OrdinalIgnoreCase)))
                {
                    return (string?)candidate["create"] is { } createdType ? TypeFields(schema, createdType) : null;
                }
            }
        }
        if (id is null || !Guid.TryParse(id, out _))
        {
            return null;
        }
        var actual = await typeOfEntry(id, cancellationToken).ConfigureAwait(false);
        return actual is null ? null : TypeFields(schema, actual);
    }

    private static IReadOnlyList<ManifestField>? TypeFields(SchemaManifest schema, string typeKey) =>
        schema.Types.FirstOrDefault(t => t.Key == typeKey)?.Fields;

    private static bool VisitFields(SchemaManifest schema, JsonObject fields, IReadOnlyList<ManifestField> definitions, string pointer,
        JsonObject step, int index, IReadOnlyDictionary<string, PlanAssets.RefusedFile> refused, List<JsonObject> warnings)
    {
        foreach (var key in fields.Select(p => p.Key).ToList())
        {
            var value = fields[key];
            if (!ContainsRefused(value, refused))
            {
                continue;
            }
            var field = definitions.FirstOrDefault(f => f.Key == key);
            if (field is null)
            {
                return false;
            }
            if (!VisitField(schema, value, field, fields, key, $"{pointer}/{key}", step, index, refused, warnings))
            {
                return false;
            }
        }
        return true;
    }

    private static bool VisitField(SchemaManifest schema, JsonNode? value, ManifestField field, JsonObject container, string key, string pointer,
        JsonObject step, int index, IReadOnlyDictionary<string, PlanAssets.RefusedFile> refused, List<JsonObject> warnings)
    {
        switch (field.Kind)
        {
            case "component":
                if (value is JsonObject single && (string?)single["type"] is { } singleType
                    && schema.Types.FirstOrDefault(t => t.Key == singleType) is { } singleDefinition
                    && single["fields"] is JsonObject singleFields)
                {
                    return VisitFields(schema, singleFields, singleDefinition.Fields, $"{pointer}/fields", step, index, refused, warnings);
                }
                return LeaveOut(field, container, key, pointer, value, step, index, refused, warnings);
            case "components":
                if (value is JsonArray components)
                {
                    for (var item = 0; item < components.Count; item++)
                    {
                        if (components[item] is not JsonObject itemComponent)
                        {
                            if (ContainsRefused(components[item], refused))
                            {
                                return false;
                            }
                            continue;
                        }
                        if (ContainsRefused(itemComponent, refused))
                        {
                            if ((string?)itemComponent["type"] is not { } itemType
                                || schema.Types.FirstOrDefault(t => t.Key == itemType) is not { } itemComponentDefinition
                                || itemComponent["fields"] is not JsonObject itemFields
                                || !VisitFields(schema, itemFields, itemComponentDefinition.Fields, $"{pointer}/{item}/fields", step, index, refused, warnings))
                            {
                                return false;
                            }
                        }
                    }
                    return true;
                }
                return LeaveOut(field, container, key, pointer, value, step, index, refused, warnings);
            case "object":
                if (value is JsonObject plainObject && schema.Objects?.FirstOrDefault(o => o.Name == field.Object) is { } objectDefinition)
                {
                    return VisitFields(schema, plainObject, objectDefinition.Fields, pointer, step, index, refused, warnings);
                }
                return LeaveOut(field, container, key, pointer, value, step, index, refused, warnings);
            case "objects":
                if (value is JsonArray objects && schema.Objects?.FirstOrDefault(o => o.Name == field.Object) is { } itemDefinition)
                {
                    for (var item = 0; item < objects.Count; item++)
                    {
                        if (objects[item] is not JsonObject itemObject)
                        {
                            if (ContainsRefused(objects[item], refused))
                            {
                                return false;
                            }
                            continue;
                        }
                        if (!ContainsRefused(itemObject, refused))
                        {
                            continue;
                        }
                        if (itemObject["fields"] is not JsonObject itemFields
                            || !VisitFields(schema, itemFields, itemDefinition.Fields, $"{pointer}/{item}/fields", step, index, refused, warnings))
                        {
                            return false;
                        }
                    }
                    return true;
                }
                return LeaveOut(field, container, key, pointer, value, step, index, refused, warnings);
            default:
                return LeaveOut(field, container, key, pointer, value, step, index, refused, warnings);
        }
    }

    private static bool LeaveOut(ManifestField field, JsonObject container, string key, string pointer, JsonNode? value,
        JsonObject step, int index, IReadOnlyDictionary<string, PlanAssets.RefusedFile> refused, List<JsonObject> warnings)
    {
        if (field.Required)
        {
            return false;
        }
        var files = RefusedIn(value, refused).ToList();
        container.Remove(key);
        foreach (var file in files)
        {
            warnings.Add(new JsonObject
            {
                ["code"] = "skippedFile",
                ["path"] = pointer,
                ["message"] = $"{Describe(step, index)}: skipped field '{pointer}': the file {file.Relative} was refused ({file.Message})",
                ["file"] = file.Relative,
            });
        }
        return true;
    }

    private static bool ContainsRefused(JsonNode? node, IReadOnlyDictionary<string, PlanAssets.RefusedFile> refused) =>
        RefusedIn(node, refused).Any();

    private static IEnumerable<PlanAssets.RefusedFile> RefusedIn(JsonNode? node, IReadOnlyDictionary<string, PlanAssets.RefusedFile> refused)
    {
        switch (node)
        {
            case JsonObject o when PlanAssets.TryLocal(o, out var local):
                if (refused.TryGetValue(local.Path, out var file))
                {
                    yield return file;
                }
                break;
            case JsonObject o:
                foreach (var (_, child) in o)
                {
                    foreach (var found in RefusedIn(child, refused))
                    {
                        yield return found;
                    }
                }
                break;
            case JsonArray a:
                foreach (var child in a)
                {
                    foreach (var found in RefusedIn(child, refused))
                    {
                        yield return found;
                    }
                }
                break;
        }
    }

    private static string Describe(JsonObject step, int index)
    {
        var action = step.ContainsKey("create") ? "create" : step.ContainsKey("set") ? "set" : step.ContainsKey("move") ? "move"
            : step.ContainsKey("delete") ? "delete" : step.ContainsKey("unpublish") ? "unpublish" : "?";
        string? target;
        if (action == "create")
        {
            target = (string?)step["key"] ?? (step["id"] is JsonValue id && id.TryGetValue<string>(out var explicitId) ? explicitId : null);
        }
        else
        {
            target = step[action] switch
            {
                JsonObject o when (string?)o["$key"] is { } key => key,
                JsonObject o when (string?)o["id"] is { } id => id,
                JsonValue v when v.TryGetValue<string>(out var literal) => literal,
                _ => null,
            };
        }
        return target is null ? $"Step {index} ({action})" : $"Step {index} ({action} '{target}')";
    }
}
