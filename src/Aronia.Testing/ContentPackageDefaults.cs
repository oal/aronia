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
    /// fields have no default in the manifest and are left out of the comparison. <paramref name="modelType"/> is the
    /// generated partial class that declares <c>Model</c> (its private serializers write the plain objects).
    /// </summary>
    public static IReadOnlyList<string> Compare(Assembly package, ContentModel model, Type modelType)
    {
        var differences = new List<string>();
        var manifest = JsonNode.Parse(model.ManifestJson)!.AsObject();
        var contentTypes = new HashSet<Type>(model.Types.Select(t => t.ClrType));
        CompareContentTypes(package, model, manifest, differences);
        CompareObjects(package, modelType, manifest, contentTypes, differences);
        return differences;
    }

    private static void CompareContentTypes(Assembly package, ContentModel model, JsonObject manifest, List<string> differences)
    {
        foreach (var info in model.Types)
        {
            if (info.ClrType.Assembly != package)
            {
                continue;
            }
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
    }

    private static void CompareObjects(Assembly package, Type modelType, JsonObject manifest, HashSet<Type> contentTypes, List<string> differences)
    {
        if (manifest["objects"] is not JsonArray objects)
        {
            return;
        }
        foreach (var node in objects)
        {
            var declaration = node!.AsObject();
            var name = (string?)declaration["name"] ?? "";
            var candidates = package.GetTypes().Where(t => t.Name == name && !contentTypes.Contains(t)).ToList();
            if (candidates.Count == 0)
            {
                continue;
            }
            MethodInfo? serializer = null;
            Type? objectType = null;
            foreach (var candidate in candidates)
            {
                serializer = FindSerializer(modelType, candidate);
                if (serializer is not null)
                {
                    objectType = candidate;
                    break;
                }
            }
            if (objectType is null || serializer is null)
            {
                differences.Add($"{name}: no generated serializer was found for the package's plain object");
                continue;
            }
            var instance = NewInstance(objectType, name, differences);
            if (instance is null)
            {
                continue;
            }
            JsonObject fresh;
            try
            {
                fresh = (JsonObject)serializer.Invoke(null, [instance])!;
            }
            catch (TargetInvocationException exception)
            {
                differences.Add($"{name}: serializing a new instance threw {exception.InnerException?.Message ?? exception.Message}");
                continue;
            }
            CompareFields(name, fresh, declaration, differences);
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

    private static MethodInfo? FindSerializer(Type modelType, Type objectType) =>
        modelType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(method => typeof(JsonObject).IsAssignableFrom(method.ReturnType) &&
                method.GetParameters() is [{ } parameter] && parameter.ParameterType == objectType);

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
