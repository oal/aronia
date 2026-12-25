using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// Checks a host's own compiled model's <c>types[].startingContent</c> once at startup: the core's own normalisation and
/// field checks, so anything a starting value can't write is a startup error (<see cref="InvalidManifestException"/>),
/// never a failure of somebody's <c>entries.create</c>. Never called on a stored or applied manifest. The generator
/// checks what it can at build time (ARN0042); this is the final check for the rest, Markdown's conversion and
/// nodes/marks included.
/// </summary>
internal static class StartingContentCheck
{
    public static void Check(ContentSchema schema, RichTextOptions? richText = null)
    {
        var maxNodes = richText?.MaxNodes ?? RichTextValidator.DefaultMaxNodes;
        foreach (var type in schema.Types)
        {
            if (type.Manifest.StartingContent is not { } content)
            {
                continue;
            }
            if (type.IsComponent && !type.Standalone)
            {
                throw Invalid(type, "a component type that isn't standalone can't have starting content");
            }
            var normalizer = new ValueNormalizer(schema) { MaxRichTextNodes = maxNodes };
            var normalized = new JsonObject();
            foreach (var property in content)
            {
                var key = property.Key;
                var field = type.FindField(key);
                if (field is null)
                {
                    throw Invalid(type, $"/{key}: '{type.Key}' has no field '{key}'");
                }
                if (field.Retired)
                {
                    throw Invalid(type, $"/{key}: '{key}' is [Retired] and can't have starting content");
                }
                if (field.Kind is FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link or FieldKind.Blob)
                {
                    throw Invalid(type, $"/{key}: '{key}' is a {field.Kind} field; references, assets and links aren't supported in starting content");
                }
                if (field.BuiltIn && field.Key == "slug")
                {
                    throw Invalid(type, $"/{key}: 'slug' is the page's address, which every page makes for itself");
                }
                if (field.Manifest.Constraints?.Unique == true)
                {
                    throw Invalid(type, $"/{key}: '{key}' is [Unique]; every new entry would start with the same value");
                }
                if (type.SingletonKey == key)
                {
                    throw Invalid(type, $"/{key}: '{key}' is the singleton's Key; every new entry would start with the same key");
                }
                try
                {
                    normalized[key] = normalizer.Normalize(field, property.Value?.DeepClone(), "/fields/" + key);
                }
                catch (ProblemException ex)
                {
                    throw Invalid(type, $"/{key}: {ex.Problem.Detail}");
                }
            }
            if (normalizer.References.Count > 0)
            {
                throw Invalid(type, $"references aren't supported in starting content ({normalizer.References[0].Pointer})");
            }
            if (normalizer.Blobs.Count > 0)
            {
                throw Invalid(type, "uploaded blobs aren't supported in starting content");
            }
            var patterns = new PatternCheck();
            foreach (var property in content)
            {
                var key = property.Key;
                var field = type.FindField(key)!;
                var holder = new JsonObject { [key] = normalized[key]?.DeepClone() };
                var issue = FieldValues.CheckField(field, holder, "/fields/" + key, null, patterns)
                    .FirstOrDefault(i => i.Code != "requiredMissing");
                if (issue is not null)
                {
                    throw Invalid(type, $"/{key}: {issue.Message}");
                }
            }
        }
    }

    private static InvalidManifestException Invalid(ContentTypeSchema type, string message) =>
        new($"The starting content of '{type.Key}' is invalid: {message}.");
}
