using System.Reflection;
using System.Text.Json.Nodes;

namespace Aronia.Testing;

/// <summary>
/// The backstop for content types from packages (docs/spec/04-schema.md#content-types-from-packages): for every content
/// type and plain object of a package, a new C# instance's serialized fields must equal the defaults in the site's
/// manifest. A test calls <see cref="Compare"/> with the loaded package assembly and the generated site model.
/// </summary>
public static class ContentPackageDefaults
{
    /// <summary>
    /// Compares every content type and plain object of <paramref name="package"/> with the defaults in
    /// <paramref name="model"/>'s manifest. Returns one text per difference; an empty list means they agree. Required
    /// fields have no default in the manifest and are left out of the comparison. Throws when the model has no content
    /// type or plain object from that assembly.
    /// </summary>
    public static IReadOnlyList<string> Compare(Assembly package, ContentModel model)
    {
        var differences = new List<string>();
        var manifest = JsonNode.Parse(model.ManifestJson)!.AsObject();
        var contentTypes = model.Types.Where(t => t.ClrType.Assembly == package).ToList();
        var objects = model.PackageObjects.Where(o => o.ClrType.Assembly == package).ToList();
        if (contentTypes.Count == 0 && objects.Count == 0)
        {
            throw new ArgumentException(
                $"The assembly '{package.FullName}' has no content types or plain objects in this model. Pass the content package's assembly, not '{package.FullName}'.",
                nameof(package));
        }
        foreach (var info in contentTypes)
        {
            var declaration = manifest["types"]!.AsArray().FirstOrDefault(t => (string?)t!["key"] == info.Key)?.AsObject();
            if (declaration is null)
            {
                differences.Add($"{info.ClrType.Name}: the manifest has no type '{info.Key}'");
                continue;
            }
            var instance = NewInstance(info.ClrType, info.Key, differences);
            if (instance is null)
            {
                continue;
            }
            CompareFields(info.ClrType.Name, info.ToFields(instance), declaration, differences);
        }
        CompareObjects(objects, manifest, differences);
        return differences;
    }

    private static void CompareObjects(IReadOnlyList<IObjectTypeInfo> objects, JsonObject manifest, List<string> differences)
    {
        if (manifest["objects"] is not JsonArray declarations)
        {
            return;
        }
        foreach (var info in objects)
        {
            var declaration = declarations.FirstOrDefault(o => (string?)o!["name"] == info.ClrType.Name)?.AsObject();
            if (declaration is null)
            {
                differences.Add($"{info.ClrType.Name}: the manifest has no plain object of that name");
                continue;
            }
            var instance = NewInstance(info.ClrType, info.ClrType.Name, differences);
            if (instance is null)
            {
                continue;
            }
            try
            {
                CompareFields(info.ClrType.Name, info.ToFields(instance), declaration, differences);
            }
            catch (Exception exception)
            {
                differences.Add($"{info.ClrType.Name}: serializing a new instance threw {exception.Message}");
            }
        }
    }

    private static object? NewInstance(Type type, string label, List<string> differences)
    {
        try
        {
            return Activator.CreateInstance(type);
        }
        catch (Exception exception)
        {
            differences.Add($"{label}: creating a new instance threw {exception.Message}");
            return null;
        }
    }

    private static void CompareFields(string label, JsonObject fresh, JsonObject declaration, List<string> differences)
    {
        foreach (var fieldNode in declaration["fields"]!.AsArray())
        {
            var field = fieldNode!.AsObject();
            if ((bool?)field["required"] == true)
            {
                continue;
            }
            var key = (string?)field["key"] ?? "";
            var expected = field["default"];
            if (!fresh.TryGetPropertyValue(key, out var actual))
            {
                differences.Add($"{label}.{key}: a new instance has no value, and the manifest's default is {Show(expected)}");
                continue;
            }
            if (!JsonNode.DeepEquals(actual, expected))
            {
                differences.Add($"{label}.{key}: a new instance has {Show(actual)}, and the manifest's default is {Show(expected)}");
            }
        }
    }

    private static string Show(JsonNode? node) => node is null ? "null" : node.ToJsonString();
}
