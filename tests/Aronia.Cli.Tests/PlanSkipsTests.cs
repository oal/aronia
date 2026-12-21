using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary><c>--skip-refused-files</c>: which optional fields a refused file can be left out of, and the warning pointers.</summary>
public sealed class PlanSkipsTests
{
    private const string Folder = "/plan";

    private static JsonObject Local(string path, string name) =>
        PlanAssets.Local(new JsonObject { ["name"] = name }, Path.Combine(Folder, path), Folder);

    private static PlanAssets.RefusedFile Refused(string relative, string code = "usage", string reason = "badUpload") =>
        new(Path.Combine(Folder, relative), relative, code, reason, "the host refused the file");

    private static Task<IReadOnlyList<JsonObject>?> RemoveAsync(JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, SchemaManifest schema) =>
        PlanSkips.RemoveAsync(document, refused, schema, (_, _) => Task.FromResult<string?>(null), CancellationToken.None);

    private static SchemaManifest CardModel() => new()
    {
        Types =
        [
            new ManifestType
            {
                Key = "card", Name = "Card", Kind = "entry",
                Fields = [new ManifestField { Key = "blocks", Kind = "objects", Object = "Block" }],
            },
        ],
        Objects =
        [
            new ManifestObject
            {
                Name = "Block",
                Fields =
                [
                    new ManifestField { Key = "text", Kind = "text", Required = true },
                    new ManifestField { Key = "image", Kind = "asset" },
                    new ManifestField { Key = "attachment", Kind = "blob" },
                    new ManifestField { Key = "requiredImage", Kind = "asset", Required = true },
                ],
            },
        ],
    };

    private static JsonObject CardPlan(JsonObject blockFields) => new()
    {
        ["steps"] = new JsonArray
        {
            new JsonObject
            {
                ["create"] = "card",
                ["key"] = "card-a",
                ["fields"] = new JsonObject
                {
                    ["blocks"] = new JsonArray
                    {
                        new JsonObject { ["key"] = "b1", ["fields"] = blockFields },
                        new JsonObject { ["fields"] = new JsonObject { ["text"] = "kept" } },
                    },
                },
            },
        },
    };

    [Fact]
    public async Task Objects_list_items_leave_out_their_optional_asset_and_blob_fields_with_pointer_warnings()
    {
        var image = Local("photos/broken.jpg", "broken.jpg");
        var attachment = Local("files/broken.pdf", "broken.pdf");
        var document = CardPlan(new JsonObject { ["text"] = "one", ["image"] = image, ["attachment"] = attachment });
        var warnings = await RemoveAsync(document, [Refused("photos/broken.jpg"), Refused("files/broken.pdf", "validation", "badUpload")], CardModel());

        Assert.NotNull(warnings);
        Assert.Equal(
            ["/steps/0/fields/blocks/0/fields/image", "/steps/0/fields/blocks/0/fields/attachment"],
            warnings.Select(w => (string?)w["path"]));
        Assert.All(warnings, w => Assert.Equal("skippedFile", (string?)w["code"]));
        var item = document["steps"]![0]!["fields"]!["blocks"]![0]!["fields"]!.AsObject();
        Assert.Equal("one", (string?)item["text"]);
        Assert.Null(item["image"]);
        Assert.Null(item["attachment"]);
        Assert.Equal("kept", (string?)document["steps"]![0]!["fields"]!["blocks"]![1]!["fields"]!["text"]);
    }

    [Fact]
    public async Task Objects_list_items_refuse_to_skip_a_required_nested_asset_field()
    {
        var image = Local("photos/broken.jpg", "broken.jpg");
        var document = CardPlan(new JsonObject { ["text"] = "one", ["requiredImage"] = image });

        var warnings = await RemoveAsync(document, [Refused("photos/broken.jpg")], CardModel());

        Assert.Null(warnings);
    }

    [Fact]
    public async Task Nested_components_and_plain_objects_warn_with_their_plan_pointers()
    {
        var schema = new SchemaManifest
        {
            Types =
            [
                new ManifestType
                {
                    Key = "page", Name = "Page", Kind = "page",
                    Fields =
                    [
                        new ManifestField { Key = "sections", Kind = "components", Components = ["banner"] },
                        new ManifestField { Key = "seo", Kind = "object", Object = "Seo" },
                    ],
                },
                new ManifestType
                {
                    Key = "banner", Name = "Banner", Kind = "component",
                    Fields = [new ManifestField { Key = "image", Kind = "asset" }],
                },
            ],
            Objects =
            [
                new ManifestObject { Name = "Seo", Fields = [new ManifestField { Key = "image", Kind = "asset" }] },
            ],
        };
        var document = new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["create"] = "page",
                    ["key"] = "p",
                    ["fields"] = new JsonObject
                    {
                        ["sections"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "banner",
                                ["fields"] = new JsonObject { ["image"] = Local("photos/a.jpg", "a.jpg") },
                            },
                        },
                        ["seo"] = new JsonObject { ["image"] = Local("photos/b.jpg", "b.jpg") },
                    },
                },
            },
        };

        var warnings = await RemoveAsync(document, [Refused("photos/a.jpg"), Refused("photos/b.jpg")], schema);

        Assert.NotNull(warnings);
        Assert.Equal(
            ["/steps/0/fields/sections/0/fields/image", "/steps/0/fields/seo/image"],
            warnings.Select(w => (string?)w["path"]));
    }
}
