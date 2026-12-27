using System.Text.Json.Nodes;

namespace Aronia.Testing;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): a test model
/// that includes only the package keeps the current manifest, and its committed copy from the latest release is the
/// baseline. A change the schema plan would refuse or delete at a site must not pass here: a type, field, plain object
/// or enum member gone in a way the released manifest didn't retire or rename, a changed kind, a field that became
/// required or a new required field without a default, a narrowed list of allowed component or reference types, or
/// <c>matched</c>/<c>matchedInvariant</c> turned on.
/// </summary>
public static class ContentPackageReleases
{
    /// <summary>
    /// Compares the manifest of the latest release with the current one. Returns one text per difference; an empty list
    /// means the package only made changes the schema plan can apply and only removed what it retired or renamed.
    /// For a first release, commit the current manifest as the baseline; at a release, move the committed baseline by
    /// hand when a break is intended, and say so in the package's release notes.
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
        var differences = new List<string>();
        var released = JsonNode.Parse(releasedManifestJson)!.AsObject();
        var current = JsonNode.Parse(currentManifestJson)!.AsObject();
        var releasedTypes = Array(released["types"]).OfType<JsonObject>().ToList();
        var currentTypes = Array(current["types"]).OfType<JsonObject>().ToList();
        var releasedObjects = Array(released["objects"]).OfType<JsonObject>().ToList();
        var currentObjects = Array(current["objects"]).OfType<JsonObject>().ToList();
        var releasedEnums = Array(released["enums"]).OfType<JsonObject>().ToList();
        var currentEnums = Array(current["enums"]).OfType<JsonObject>().ToList();
        // A type renamed with [RenamedFrom] is the same type under its new key in lists of targets and components.
        var typeRenames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var now in currentTypes)
        {
            var key = (string?)now["key"] ?? "";
            foreach (var old in RenamedFrom(now))
            {
                if (releasedTypes.Any(t => (string?)t["key"] == old) && !typeRenames.ContainsKey(old))
                {
                    typeRenames[old] = key;
                }
            }
        }

        foreach (var type in releasedTypes)
        {
            var key = (string?)type["key"] ?? "";
            var now = FindType(currentTypes, key);
            if (now is null)
            {
                if ((bool?)type["retired"] != true)
                {
                    differences.Add($"type '{key}' is gone and wasn't retired or renamed with [RenamedFrom] in the released manifest");
                }
                continue;
            }
            var releasedKind = (string?)type["kind"] ?? "";
            var currentKind = (string?)now["kind"] ?? "";
            if (releasedKind != currentKind)
            {
                differences.Add($"type '{key}' changed kind from {releasedKind} to {currentKind}; the schema plan can't apply that, so add a new type instead");
            }
            CompareFields(key, type, now, differences, typeRenames);
        }
        foreach (var obj in releasedObjects)
        {
            var name = (string?)obj["name"] ?? "";
            var now = currentObjects.FirstOrDefault(o => (string?)o["name"] == name);
            if (now is null)
            {
                if (!RemovalAllowed(name, isEnum: false, released, current, new HashSet<string>(StringComparer.Ordinal)))
                {
                    differences.Add($"plain object '{name}' is gone, and a field that held it in the released manifest was neither retired there nor gone in a permitted way (a plain object can't be retired)");
                }
                continue;
            }
            CompareFields(name, obj, now, differences, typeRenames);
        }
        foreach (var enumDeclaration in releasedEnums)
        {
            var name = (string?)enumDeclaration["name"] ?? "";
            var now = currentEnums.FirstOrDefault(e => (string?)e["name"] == name);
            if (now is null)
            {
                if (!RemovalAllowed(name, isEnum: true, released, current, new HashSet<string>(StringComparer.Ordinal)))
                {
                    differences.Add($"enum '{name}' is gone, and a field that held it in the released manifest was neither retired there nor gone in a permitted way (an enum can't be retired)");
                }
                continue;
            }
            var values = new HashSet<string>(Array(now["values"]).Select(v => (string?)v ?? ""), StringComparer.Ordinal);
            var renamed = RenamedFromValues(enumDeclaration: now);
            foreach (var value in Array(enumDeclaration["values"]).Select(v => (string?)v ?? ""))
            {
                if (!values.Contains(value) && !renamed.Contains(value))
                {
                    differences.Add($"enum member '{name}.{value}' is gone and wasn't renamed with [RenamedFrom]");
                }
            }
        }
        return differences;
    }

    private static JsonObject? FindType(IReadOnlyList<JsonObject> types, string key) =>
        types.FirstOrDefault(t => (string?)t["key"] == key)
        ?? types.FirstOrDefault(t => RenamedFrom(t).Contains(key));

    private static JsonObject? FindField(JsonObject owner, string key) =>
        Array(owner["fields"]).OfType<JsonObject>().FirstOrDefault(f => (string?)f["key"] == key)
        ?? Array(owner["fields"]).OfType<JsonObject>().FirstOrDefault(f => RenamedFrom(f).Contains(key));

    private static void CompareFields(string owner, JsonObject released, JsonObject current, List<string> differences, IReadOnlyDictionary<string, string> typeRenames)
    {
        var releasedFields = Array(released["fields"]).OfType<JsonObject>().ToList();
        var currentFields = Array(current["fields"]).OfType<JsonObject>().ToList();
        var matchedCurrent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in releasedFields)
        {
            var key = (string?)field["key"] ?? "";
            var now = FindField(current, key);
            if (now is null)
            {
                if ((bool?)field["retired"] != true)
                {
                    differences.Add($"field '{owner}.{key}' is gone and wasn't retired or renamed with [RenamedFrom] in the released manifest");
                }
                continue;
            }
            matchedCurrent.Add((string?)now["key"] ?? "");
            var path = $"{owner}.{key}";
            var releasedKind = KindOf(field);
            var currentKind = KindOf(now);
            if (releasedKind != currentKind)
            {
                differences.Add($"field '{path}' changed kind from {releasedKind} to {currentKind}; the schema plan can't apply that, so add a new field instead");
            }
            if ((bool?)field["required"] != true && (bool?)now["required"] == true)
            {
                differences.Add($"field '{path}' became required; the schema plan needs a migration or a default for values already stored");
            }
            if (Narrows(field, now, "targets", typeRenames))
            {
                differences.Add($"field '{path}' stopped allowing reference target(s) {string.Join(", ", Removed(field, now, "targets", typeRenames))}; the schema plan checks published values for that");
            }
            if (Narrows(field, now, "components", typeRenames))
            {
                differences.Add($"field '{path}' stopped allowing component type(s) {string.Join(", ", Removed(field, now, "components", typeRenames))}; the schema plan checks stored values for that");
            }
            if ((bool?)field["matched"] != true && (bool?)now["matched"] == true)
            {
                differences.Add($"field '{path}' turned [Matched] on; the schema plan can't turn a matched list on with existing languages");
            }
            if ((bool?)field["matchedInvariant"] != true && (bool?)now["matchedInvariant"] == true)
            {
                differences.Add($"field '{path}' turned [MatchedInvariant] on; the schema plan can't make an item field the same in every language with existing lists");
            }
        }
        foreach (var field in currentFields)
        {
            var key = (string?)field["key"] ?? "";
            if (matchedCurrent.Contains(key) || releasedFields.Any(f => RenamedFrom(field).Contains((string?)f["key"] ?? "")))
            {
                continue;
            }
            if ((bool?)field["required"] == true && field["default"] is null)
            {
                differences.Add($"field '{owner}.{key}' is new and required without a default; entries published before the change would need a value");
            }
        }
    }

    private static bool Narrows(JsonObject released, JsonObject current, string property, IReadOnlyDictionary<string, string> typeRenames) =>
        Removed(released, current, property, typeRenames).Any();

    private static IEnumerable<string> Removed(JsonObject released, JsonObject current, string property, IReadOnlyDictionary<string, string> typeRenames)
    {
        var was = Strings(released[property]);
        var now = Strings(current[property]);
        return was.Where(v => !now.Contains(v) && !(typeRenames.TryGetValue(v, out var renamed) && now.Contains(renamed)));
    }

    private static string KindOf(JsonObject field)
    {
        var kind = (string?)field["kind"] ?? "";
        var format = (string?)field["format"];
        var item = field["item"] as JsonObject;
        var text = format is null ? kind : $"{kind}({format})";
        if (item is not null)
        {
            var itemKind = (string?)item["kind"] ?? "";
            var itemFormat = (string?)item["format"];
            text += $" of {(itemFormat is null ? itemKind : $"{itemKind}({itemFormat})")}";
        }
        return text;
    }

    private static bool RemovalAllowed(string name, bool isEnum, JsonObject released, JsonObject current, HashSet<string> visiting)
    {
        var token = (isEnum ? "e:" : "o:") + name;
        if (!visiting.Add(token))
        {
            return true;
        }
        try
        {
            foreach (var (ownerKind, ownerName, field) in Holders(released, name, isEnum))
            {
                if (HolderFieldExists(ownerKind, ownerName, field, current, released))
                {
                    // The field is still there, so values of the removed type can still be stored.
                    return false;
                }
                if ((bool?)field["retired"] == true)
                {
                    continue;
                }
                if (!OwnerGoneInPermittedWay(ownerKind, ownerName, released, current, visiting))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            visiting.Remove(token);
        }
    }

    private static bool HolderFieldExists(string ownerKind, string ownerName, JsonObject field, JsonObject current, JsonObject released)
    {
        var key = (string?)field["key"] ?? "";
        if (ownerKind == "type")
        {
            var nowOwner = FindType(Array(current["types"]).OfType<JsonObject>().ToList(), ownerName);
            return nowOwner is not null && FindField(nowOwner, key) is not null;
        }
        var nowObject = Array(current["objects"]).OfType<JsonObject>().FirstOrDefault(o => (string?)o["name"] == ownerName);
        return nowObject is not null && FindField(nowObject, key) is not null;
    }

    private static bool OwnerGoneInPermittedWay(string ownerKind, string ownerName, JsonObject released, JsonObject current, HashSet<string> visiting)
    {
        if (ownerKind == "type")
        {
            var nowOwner = FindType(Array(current["types"]).OfType<JsonObject>().ToList(), ownerName);
            if (nowOwner is not null)
            {
                // The type is still in the model (under this or a renamed key); its field was removed on its own.
                return false;
            }
            var wasOwner = Array(released["types"]).OfType<JsonObject>().FirstOrDefault(t => (string?)t["key"] == ownerName);
            return wasOwner is not null && (bool?)wasOwner["retired"] == true;
        }
        var nowObject = Array(current["objects"]).OfType<JsonObject>().FirstOrDefault(o => (string?)o["name"] == ownerName);
        if (nowObject is not null)
        {
            return false;
        }
        return RemovalAllowed(ownerName, isEnum: false, released, current, visiting);
    }

    private static IEnumerable<(string OwnerKind, string OwnerName, JsonObject Field)> Holders(JsonObject manifest, string name, bool isEnum)
    {
        foreach (var type in Array(manifest["types"]).OfType<JsonObject>())
        {
            var typeName = (string?)type["key"] ?? "";
            foreach (var field in Array(type["fields"]).OfType<JsonObject>().Concat(Array(type["computed"]).OfType<JsonObject>()))
            {
                if (Holds(field, name, isEnum))
                {
                    yield return ("type", typeName, field);
                }
            }
        }
        foreach (var obj in Array(manifest["objects"]).OfType<JsonObject>())
        {
            var objName = (string?)obj["name"] ?? "";
            foreach (var field in Array(obj["fields"]).OfType<JsonObject>())
            {
                if (Holds(field, name, isEnum))
                {
                    yield return ("object", objName, field);
                }
            }
        }
    }

    private static bool Holds(JsonObject field, string name, bool isEnum)
    {
        if (isEnum)
        {
            if ((string?)field["enum"] == name)
            {
                return true;
            }
            return field["item"] is JsonObject item && (string?)item["enum"] == name;
        }
        return (string?)field["object"] == name;
    }

    private static JsonArray Array(JsonNode? node) => node as JsonArray ?? new JsonArray();
    private static HashSet<string> Strings(JsonNode? node) =>
        (node as JsonArray)?.Select(v => (string?)v ?? "").ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
    private static HashSet<string> RenamedFrom(JsonObject declaration) => Strings(declaration["renamedFrom"]);
    private static HashSet<string> RenamedFromValues(JsonObject enumDeclaration)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (enumDeclaration["renamedFrom"] is JsonObject map)
        {
            foreach (var pair in map)
            {
                foreach (var old in Strings(pair.Value))
                {
                    result.Add(old);
                }
            }
        }
        return result;
    }
}
