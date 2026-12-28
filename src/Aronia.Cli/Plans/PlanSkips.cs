using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// <c>--skip-refused-files</c>: leaves out a refused file where it is an optional field's whole value or an item of a
/// reference list, with a warning naming the step, the field and the file. Anywhere else (a required field, the file an
/// asset entry is created for, rich text, a place the model doesn't name) leaving it out would lose more than the file,
/// so the plan is refused.
/// </summary>
internal sealed class PlanSkips
{
    private readonly JsonObject _document;
    private readonly SchemaManifest _schema;
    private readonly Dictionary<string, PlanAssets.RefusedFile> _refused;
    private readonly List<JsonObject> _warnings = [];
    private readonly List<string> _kept = [];

    /// <summary>What the plan had left out: a warning per removed value, and the pointers of the refused files that can't be (then the plan can't be applied).</summary>
    internal sealed record Result(IReadOnlyList<JsonObject> Warnings, IReadOnlyList<string> Kept);

    private PlanSkips(JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, SchemaManifest schema)
    {
        _document = document;
        _schema = schema;
        _refused = refused.ToDictionary(f => f.Path, StringComparer.Ordinal);
    }

    /// <summary>Removes the values that hold refused files from <paramref name="document"/>.</summary>
    public static async Task<Result> RemoveAsync(Connection connection, JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, CancellationToken cancellationToken)
    {
        var schema = await FieldValues.SchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        var operation = (await connection.CatalogAsync(cancellationToken).ConfigureAwait(false)).Get("entries.get");
        var changeset = document["changeset"] is JsonObject named ? Text(named["id"]) : null;
        return await RemoveAsync(document, refused, schema, async (id, ct) =>
        {
            // As the plan's changeset sees the entry; it may not exist yet, when the plan gives the id of the one it makes.
            return (changeset is null ? null : await TypeAsync(new JsonObject { ["entry"] = id, ["changeset"] = changeset }).ConfigureAwait(false))
                ?? await TypeAsync(new JsonObject { ["entry"] = id }).ConfigureAwait(false);

            async Task<string?> TypeAsync(JsonObject input)
            {
                try
                {
                    // Not through Exec: the read's own warnings aren't the apply's.
                    return Text((await OperationCaller.CallAsync(connection, operation, input, new CallOptions(), ct).ConfigureAwait(false)).Data?["type"]);
                }
                catch (CliProblemException e) when (e.Problem.Code == "not_found")
                {
                    return null;
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<Result> RemoveAsync(JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, SchemaManifest schema,
        Func<string, CancellationToken, Task<string?>> typeOfEntry, CancellationToken cancellationToken)
    {
        var skips = new PlanSkips(document, refused, schema);
        foreach (var (name, value) in document)
        {
            if (name != "steps")
            {
                skips.Keep(value, $"/{name}");
            }
        }
        var steps = document["steps"] as JsonArray ?? [];
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step || !skips.Holds(step))
            {
                continue;
            }
            foreach (var (name, value) in step)
            {
                if (name != "fields")
                {
                    skips.Keep(value, $"/steps/{index}/{name}");
                }
            }
            if (!skips.Holds(step["fields"]))
            {
                continue;
            }
            var (type, created) = await skips.TypeOfAsync(step, typeOfEntry, cancellationToken).ConfigureAwait(false);
            if (step["fields"] is not JsonObject fields || type is null)
            {
                skips.Keep(step["fields"], $"/steps/{index}/fields");
                continue;
            }
            // An asset entry the plan makes is its file: without it there would be an empty asset that other steps refer to.
            var needsFile = created && type.AssetKind is not null;
            skips.VisitFields(fields, type.Fields, $"/steps/{index}/fields", Describe(step, index), skips.Computed(type), needsFile);
        }
        return new Result(skips._warnings, skips._kept);
    }

    /// <summary>The type of the entry a create or set step writes (null when it can't be told), and whether the plan creates it.</summary>
    private async Task<(ManifestType? Type, bool Created)> TypeOfAsync(JsonObject step, Func<string, CancellationToken, Task<string?>> typeOfEntry, CancellationToken cancellationToken)
    {
        if (Text(step["create"]) is { } create)
        {
            return (Type(create), true);
        }
        var (key, id) = Target(step["set"]);
        var target = key is null ? id : IdOf(key);
        foreach (var candidate in (_document["steps"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Text(candidate["create"]) is { } made
                && ((key is not null && Text(candidate["key"]) == key)
                    || (target is not null && string.Equals(Text(candidate["id"]) ?? (Text(candidate["key"]) is { } other ? IdOf(other) : null), target, StringComparison.OrdinalIgnoreCase))))
            {
                return (Type(made), true);
            }
        }
        return (Guid.TryParse(target, out _) && await typeOfEntry(target, cancellationToken).ConfigureAwait(false) is { } actual ? Type(actual) : null, false);
    }

    private string? IdOf(string key) =>
        Guid.TryParse(Text(_document["namespace"]), out var ns) ? DeterministicIds.Create(ns, key).ToString() : null;

    private ManifestType? Type(string? key) => key is null ? null : _schema.Types.FirstOrDefault(t => t.Key == key);

    private HashSet<string>? Computed(ManifestType? type) =>
        type?.Computed is { Count: > 0 } computed ? new HashSet<string>(computed.Select(c => c.Key), StringComparer.Ordinal) : null;

    private void VisitFields(JsonObject fields, IReadOnlyList<ManifestField> definitions, string pointer, string step, HashSet<string>? computed,
        bool needsFile = false)
    {
        foreach (var (key, value) in fields.ToList())
        {
            if (!Holds(value))
            {
                continue;
            }
            var at = $"{pointer}/{key}";
            // A renamed field's earlier key is still taken in input; a computed value's whole key is no field's.
            var field = definitions.FirstOrDefault(f => f.Key == key)
                ?? (computed?.Contains(key) == true ? null : definitions.FirstOrDefault(f => f.RenamedFrom?.Contains(key) == true));
            if (field is null)
            {
                Keep(value, at);
            }
            else if (RefusedFile(value) is { } file)
            {
                if (field.Required || (needsFile && field.Kind == "blob"))
                {
                    _kept.Add(at);
                    continue;
                }
                fields.Remove(key);
                Warn(file, at, step);
            }
            else
            {
                VisitInside(value, field, at, step);
            }
        }
    }

    /// <summary>A value with a refused file somewhere inside it: never left out whole, since it holds more than the file.</summary>
    private void VisitInside(JsonNode? value, ManifestField field, string pointer, string step)
    {
        switch (field.Kind)
        {
            case "component":
                VisitItem(value, null, pointer, step);
                break;
            case "components" when value is JsonArray components:
                for (var i = 0; i < components.Count; i++)
                {
                    VisitItem(components[i], null, $"{pointer}/{i}", step);
                }
                break;
            case "object" when value is JsonObject plain && Object(field) is { } definition:
                VisitFields(plain, definition.Fields, pointer, step, null);
                break;
            case "objects" when value is JsonArray objects && Object(field) is { } definition:
                for (var i = 0; i < objects.Count; i++)
                {
                    VisitItem(objects[i], definition.Fields, $"{pointer}/{i}", step);
                }
                break;
            case "refs" when value is JsonArray references:
                VisitReferences(references, field, pointer, step);
                break;
            default:
                Keep(value, pointer);
                break;
        }
    }

    /// <summary>A component (its fields by its type) or a list's object: <c>{ "fields": { … } }</c>.</summary>
    private void VisitItem(JsonNode? item, IReadOnlyList<ManifestField>? definitions, string pointer, string step)
    {
        if (!Holds(item))
        {
            return;
        }
        if (item is JsonObject o && o["fields"] is JsonObject fields)
        {
            var type = definitions is null ? Type(Text(o["type"])) : null;
            if ((definitions ?? type?.Fields) is { } known)
            {
                VisitFields(fields, known, $"{pointer}/fields", step, type is null ? null : Computed(type));
                return;
            }
        }
        Keep(item, pointer);
    }

    /// <summary>A reference list loses only the items whose file was refused; a required one keeps at least one.</summary>
    private void VisitReferences(JsonArray references, ManifestField field, string pointer, string step)
    {
        var items = references.ToList();
        var left = items.Count(i => RefusedFile(i) is null);
        for (var i = 0; i < items.Count; i++)
        {
            if (RefusedFile(items[i]) is not { } file || (field.Required && left == 0))
            {
                Keep(items[i], $"{pointer}/{i}");
                continue;
            }
            references.Remove(items[i]);
            Warn(file, $"{pointer}/{i}", step);
        }
    }

    private ManifestObject? Object(ManifestField field) => _schema.Objects?.FirstOrDefault(o => o.Name == field.Object);

    private void Keep(JsonNode? value, string pointer)
    {
        if (Holds(value))
        {
            _kept.Add(pointer);
        }
    }

    private void Warn(PlanAssets.RefusedFile file, string pointer, string step) => _warnings.Add(new JsonObject
    {
        ["code"] = "skippedFile",
        ["path"] = pointer,
        ["message"] = $"{step}: left out '{pointer}': the file {file.Relative} was refused ({file.Message})",
        ["file"] = file.Relative,
    });

    /// <summary>The refused file <paramref name="value"/> stands for: a <c>$blob</c> file, or an <c>$asset</c> value of one.</summary>
    private PlanAssets.RefusedFile? RefusedFile(JsonNode? value) =>
        PlanAssets.TryLocal(value, out var file) || PlanAssets.TryLocal((value as JsonObject)?["$asset"], out file) ? _refused.GetValueOrDefault(file.Path) : null;

    private bool Holds(JsonNode? node) => RefusedFile(node) is not null || node switch
    {
        JsonObject o => o.Any(p => Holds(p.Value)),
        JsonArray a => a.Any(Holds),
        _ => false,
    };

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A step's target: <c>{ "$key" }</c>, <c>{ "id" }</c> or an id.</summary>
    private static (string? Key, string? Id) Target(JsonNode? node) => node is JsonObject o ? (Text(o["$key"]), Text(o["id"])) : (null, Text(node));

    private static string Describe(JsonObject step, int index)
    {
        var create = Text(step["create"]) is not null;
        var (key, id) = create ? (Text(step["key"]), Text(step["id"])) : Target(step["set"]);
        return $"Step {index} ({(create ? "create" : "set")}{((key ?? id) is { } target ? $" '{target}'" : "")})";
    }
}
