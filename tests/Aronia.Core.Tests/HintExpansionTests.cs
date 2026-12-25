using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Hints follow what the expander leaves in a preview document (docs/spec/06-api.md#field-hints): a reference or component
/// dropped because it isn't live, or hidden, had a value and is never reported as empty.
/// </summary>
public sealed class HintExpansionTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1, "hash": "sha256:hint-expansion",
          "sites": [{ "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" }],
          "types": [
            { "key": "page", "name": "Page", "kind": "page", "fields": [
              { "key": "heading", "kind": "text", "nullable": true, "placeholder": "Heading hint" },
              { "key": "hero", "kind": "asset", "nullable": true, "targets": ["image"], "placeholder": "Hero hint" },
              { "key": "only", "kind": "component", "nullable": true, "components": ["part"], "placeholder": "Only hint" },
              { "key": "list", "kind": "components", "components": ["part"], "placeholder": "List hint" },
              { "key": "body", "kind": "richText", "components": ["part"], "placeholder": "Body hint" },
              { "key": "shared", "kind": "components", "components": ["part"] }
            ]},
            { "key": "part", "name": "Part", "kind": "component", "fields": [
              { "key": "title", "kind": "text", "nullable": true, "placeholder": "Title hint" },
              { "key": "hero", "kind": "asset", "nullable": true, "targets": ["image"], "placeholder": "Part hero hint" }
            ]},
            { "key": "image", "name": "Image", "kind": "asset", "assetKind": "image", "fields": [] }
          ]
        }
        """);

    private static readonly Guid Entry = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public async Task A_reference_or_component_left_out_because_it_is_not_live_is_not_reported_as_empty()
    {
        var deadAsset = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var deadComponent = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var liveShared = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var values = new JsonObject
        {
            ["heading"] = null,
            ["hero"] = new JsonObject { ["id"] = deadAsset.ToString() },
            ["only"] = new JsonObject { ["key"] = "o", ["type"] = "part", ["ref"] = deadComponent.ToString() },
            ["list"] = new JsonArray(new JsonObject { ["key"] = "l", ["type"] = "part", ["ref"] = deadComponent.ToString() }),
            ["body"] = new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["key"] = "q", ["componentType"] = "part", ["ref"] = deadComponent.ToString() },
                }),
            },
            ["shared"] = new JsonArray(new JsonObject { ["key"] = "s", ["type"] = "part", ["ref"] = liveShared.ToString() }),
        };
        var removed = new HashSet<(JsonObject Parent, string Key)>();
        ValueTask<IReadOnlyDictionary<Guid, ReferencedEntry>> Load(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> whole, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id => id == liveShared
                ? new ReferencedEntry(id, "part", "Shared", null, true, new JsonObject
                {
                    ["title"] = null,
                    ["hero"] = new JsonObject { ["id"] = deadAsset.ToString() },
                }) { Whole = true, Locale = "en", Size = 50 }
                : new ReferencedEntry(id, id == deadAsset ? "image" : "part", null, null, false, null)));
        await ReferenceExpander.ExpandAsync(Schema, Schema.FindType("page")!, values, Load,
            new ExpandOptions(DropNotLive: true) { Removed = (parent, key) => removed.Add((parent, key)) }, TestContext.Current.CancellationToken);

        // The expander left no value: null, an empty list, an empty rich-text document, and the nested shared one too.
        Assert.Null(values["hero"]);
        Assert.Null(values["only"]);
        Assert.Empty(values["list"]!.AsArray());
        Assert.Empty(values["body"]!["content"]!.AsArray());
        Assert.Null(values["shared"]![0]!["fields"]!["hero"]);

        var hints = HintMarker.Hints(Schema, Schema.FindType("page")!, values, Entry, Reader.Preview, null, removed);
        foreach (var key in new[] { $"{Entry}:hero", $"{Entry}:only", $"{Entry}:list", $"{Entry}:body", $"{liveShared}:hero" })
        {
            Assert.False(hints.ContainsKey(key), key);
        }
        // What is genuinely empty still hints, beside the shared component's dropped hero.
        Assert.True(hints.ContainsKey($"{Entry}:heading"));
        Assert.True(hints.ContainsKey($"{liveShared}:title"));
    }
}
