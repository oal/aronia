using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Small manifests for unit tests, written by hand in the generator's format.</summary>
internal static class TestSchemas
{
    public const string Manifest = """
        {
          "formatVersion": 1,
          "hash": "sha256:test",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "article", "name": "Article", "kind": "page", "localized": false, "titleField": "heading",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": true },
                { "key": "heading", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": { "maxLength": 10 }, "builtIn": false },
                { "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "tagline", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false, "default": "Hi", "constraints": {}, "builtIn": false },
                { "key": "minutes", "kind": "number", "format": "int32", "required": false, "nullable": false, "localized": false, "default": 0, "constraints": { "min": 0, "max": 60 }, "builtIn": false },
                { "key": "views", "kind": "number", "format": "int64", "required": false, "nullable": false, "localized": false, "default": 0, "constraints": {}, "builtIn": false },
                { "key": "rating", "kind": "number", "format": "float64", "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "featured", "kind": "boolean", "format": null, "required": false, "nullable": false, "localized": false, "default": false, "constraints": {}, "builtIn": false },
                { "key": "publishedOn", "kind": "date", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "opensAt", "kind": "time", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "startsAt", "kind": "instant", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "body", "kind": "richText", "format": null, "required": false, "nullable": false, "localized": false,
                  "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }, "constraints": {}, "builtIn": false }
              ]
            }
          ]
        }
        """;

    public static ContentSchema Schema { get; } = ContentSchema.Parse(Manifest);

    public static ContentTypeSchema Article => Schema.FindType("article")!;

    public static FieldSchema Field(string key) => Article.FindField(key)!;

    /// <summary>The test manifest with edits applied to its JSON text.</summary>
    public static ContentSchema With(string hash, params (string From, string To)[] edits)
    {
        var json = Manifest.Replace("\"sha256:test\"", $"\"{hash}\"", StringComparison.Ordinal);
        foreach (var (from, to) in edits)
        {
            Assert.Contains(from, json, StringComparison.Ordinal);
            json = json.Replace(from, to, StringComparison.Ordinal);
        }
        return ContentSchema.Parse(json);
    }
}
