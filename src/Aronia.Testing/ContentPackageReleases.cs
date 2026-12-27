using System.Text.Json.Nodes;

namespace Aronia.Testing;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): a test model
/// that includes only the package keeps the current manifest, and its committed copy from the latest release is the
/// baseline. A type, field or enum member gone from the current manifest must have been retired in the released one;
/// a rename with <c>[RenamedFrom]</c> is still there under its earlier key.
/// </summary>
public static class ContentPackageReleases
{
    /// <summary>
    /// Compares the manifest of the latest release with the current one. Returns one text per type, field or enum
    /// member that is gone and wasn't retired in the released manifest; an empty list means the package only retired
    /// what it removed. Move the committed baseline from the current manifest at a release, never earlier.
    /// </summary>
    public static IReadOnlyList<string> Compare(string releasedManifestJson, string currentManifestJson)
    {
        var differences = new List<string>();
        var released = JsonNode.Parse(releasedManifestJson)!.AsObject();
        var current = JsonNode.Parse(currentManifestJson)!.AsObject();
        var currentTypes = (current["types"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var currentObjects = (current["objects"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var currentEnums = (current["enums"] as JsonArray ?? []).OfType<JsonObject>().ToList();

        foreach (var type in (released["types"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var key = (string?)type["key"] ?? "";
            var now = currentTypes.FirstOrDefault(t => (string?)t["key"] == key)
                ?? currentTypes.FirstOrDefault(t => RenamedFrom(t).Contains(key));
            if (now is null)
            {
                if ((bool?)type["retired"] != true)
                {
                    differences.Add($"type '{key}' is gone and wasn't retired in the released manifest");
                }
                continue;
            }
            CompareFields(key, type, now, differences);
        }
        foreach (var obj in (released["objects"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = (string?)obj["name"] ?? "";
            var now = currentObjects.FirstOrDefault(o => (string?)o["name"] == name);
            if (now is null)
            {
                differences.Add($"plain object '{name}' is gone (it has no [Retired])");
                continue;
            }
            CompareFields(name, obj, now, differences);
        }
        foreach (var releasedEnum in (released["enums"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = (string?)releasedEnum["name"] ?? "";
            var now = currentEnums.FirstOrDefault(e => (string?)e["name"] == name);
            if (now is null)
            {
                differences.Add($"enum '{name}' is gone (it has no [Retired])");
                continue;
            }
            var values = new HashSet<string>((now["values"] as JsonArray ?? []).Select(v => (string?)v ?? ""), StringComparer.Ordinal);
            var renamed = (now["renamedFrom"] as JsonObject)?.SelectMany(p => (p.Value as JsonArray ?? []).Select(v => (string?)v ?? "")).ToHashSet(StringComparer.Ordinal) ?? [];
            foreach (var value in (releasedEnum["values"] as JsonArray ?? []).Select(v => (string?)v ?? ""))
            {
                if (!values.Contains(value) && !renamed.Contains(value))
                {
                    differences.Add($"enum member '{name}.{value}' is gone (it has no [Retired])");
                }
            }
        }
        return differences;
    }

    private static void CompareFields(string owner, JsonObject released, JsonObject current, List<string> differences)
    {
        var fields = (current["fields"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var field in (released["fields"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var key = (string?)field["key"] ?? "";
            var now = fields.FirstOrDefault(f => (string?)f["key"] == key) ?? fields.FirstOrDefault(f => RenamedFrom(f).Contains(key));
            if (now is null && (bool?)field["retired"] != true)
            {
                differences.Add($"field '{owner}.{key}' is gone and wasn't retired in the released manifest");
            }
        }
    }

    private static HashSet<string> RenamedFrom(JsonObject declaration) =>
        (declaration["renamedFrom"] as JsonArray ?? []).Select(v => (string?)v ?? "").ToHashSet(StringComparer.Ordinal);
}
