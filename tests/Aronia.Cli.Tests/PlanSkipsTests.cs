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

    private static PlanAssets.RefusedFile Refused(string relative) =>
        new(Path.Combine(Folder, relative), relative, "usage", "badUpload", "the host refused the file");

    private static Task<PlanSkips.Result> RemoveAsync(JsonObject document, IReadOnlyList<PlanAssets.RefusedFile> refused, SchemaManifest schema) =>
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
        var (warnings, kept) = await RemoveAsync(document, [Refused("photos/broken.jpg"), Refused("files/broken.pdf")], CardModel());

        Assert.Empty(kept);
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

        var result = await RemoveAsync(document, [Refused("photos/broken.jpg")], CardModel());

        Assert.Equal(["/steps/0/fields/blocks/0/fields/requiredImage"], result.Kept);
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

        var (warnings, kept) = await RemoveAsync(document, [Refused("photos/a.jpg"), Refused("photos/b.jpg")], schema);

        Assert.Empty(kept);
        Assert.Equal(
            ["/steps/0/fields/sections/0/fields/image", "/steps/0/fields/seo/image"],
            warnings.Select(w => (string?)w["path"]));
    }

    private static SchemaManifest StoryModel() => new()
    {
        Types =
        [
            new ManifestType
            {
                Key = "story", Name = "Story", Kind = "entry",
                Fields =
                [
                    new ManifestField { Key = "lead", Kind = "asset", RenamedFrom = ["hero"] },
                    new ManifestField { Key = "gallery", Kind = "refs" },
                    new ManifestField { Key = "sponsors", Kind = "refs", Required = true },
                    new ManifestField { Key = "body", Kind = "richText" },
                ],
            },
            new ManifestType
            {
                Key = "image", Name = "Image", Kind = "asset", AssetKind = "image",
                Fields = [new ManifestField { Key = "blob", Kind = "blob" }, new ManifestField { Key = "alt", Kind = "text" }],
            },
        ],
    };

    private static JsonObject Asset(string path) => new() { ["$asset"] = Local(path, Path.GetFileName(path)) };

    private static JsonObject Plan(params JsonObject[] steps) => new()
    {
        ["namespace"] = "2f8e6c4a-1b3d-4e5f-9a7b-8c0d1e2f3a4b",
        ["steps"] = new JsonArray([.. steps]),
    };

    private static JsonObject Story(JsonObject fields) => new() { ["create"] = "story", ["key"] = "a", ["fields"] = fields };

    [Fact]
    public async Task A_reference_list_loses_only_the_refused_files_items()
    {
        var document = Plan(Story(new JsonObject { ["gallery"] = new JsonArray { Asset("bad.jpg"), Asset("good.jpg"), new JsonObject { ["$key"] = "old" }, Asset("bad.jpg") } }));

        var (warnings, kept) = await RemoveAsync(document, [Refused("bad.jpg")], StoryModel());

        Assert.Empty(kept);
        Assert.Equal(["/steps/0/fields/gallery/0", "/steps/0/fields/gallery/3"], warnings.Select(w => (string?)w["path"]));
        var left = document["steps"]![0]!["fields"]!["gallery"]!.AsArray();
        Assert.Equal(2, left.Count);
        Assert.Equal("good.jpg", (string?)left[0]!["$asset"]!["name"]);
        Assert.Equal("old", (string?)left[1]!["$key"]);
    }

    [Fact]
    public async Task A_required_reference_list_is_never_emptied()
    {
        var some = await RemoveAsync(Plan(Story(new JsonObject { ["sponsors"] = new JsonArray { Asset("bad.jpg"), Asset("good.jpg") } })), [Refused("bad.jpg")], StoryModel());
        Assert.Empty(some.Kept);
        Assert.Single(some.Warnings);

        var all = await RemoveAsync(Plan(Story(new JsonObject { ["sponsors"] = new JsonArray { Asset("bad.jpg") } })), [Refused("bad.jpg")], StoryModel());
        Assert.Equal(["/steps/0/fields/sponsors/0"], all.Kept);
    }

    [Fact]
    public async Task A_refused_file_inside_a_larger_value_never_takes_the_rest_with_it()
    {
        // Rich text around an embedded file, and a good asset whose own field names a refused one.
        var poster = Asset("clip.mp4");
        poster["poster"] = Asset("bad.jpg");
        var body = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray { new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["fields"] = new JsonObject { ["image"] = Asset("bad.jpg") } } } } };

        var result = await RemoveAsync(Plan(Story(new JsonObject { ["body"] = body, ["lead"] = poster })), [Refused("bad.jpg")], StoryModel());

        Assert.Equal(["/steps/0/fields/body", "/steps/0/fields/lead"], result.Kept);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task An_asset_the_plan_creates_is_never_left_without_its_file()
    {
        JsonObject Blob() => new() { ["blob"] = Local("bad.jpg", "bad.jpg"), ["alt"] = "A lake" };
        var created = await RemoveAsync(Plan(new JsonObject { ["create"] = "image", ["key"] = "photo", ["fields"] = Blob() }), [Refused("bad.jpg")], StoryModel());
        Assert.Equal(["/steps/0/fields/blob"], created.Kept);

        // The same when a later set step gives the file, by key.
        var later = await RemoveAsync(Plan(
            new JsonObject { ["create"] = "image", ["key"] = "photo", ["fields"] = new JsonObject { ["alt"] = "A lake" } },
            new JsonObject { ["set"] = new JsonObject { ["$key"] = "photo" }, ["fields"] = Blob() }), [Refused("bad.jpg")], StoryModel());
        Assert.Equal(["/steps/1/fields/blob"], later.Kept);
    }

    [Fact]
    public async Task A_renamed_fields_earlier_key_is_its_field_and_an_unknown_one_is_never_dropped()
    {
        var result = await RemoveAsync(Plan(Story(new JsonObject { ["hero"] = Asset("bad.jpg"), ["nothing"] = Asset("bad.jpg") })), [Refused("bad.jpg")], StoryModel());

        Assert.Equal("/steps/0/fields/hero", (string?)Assert.Single(result.Warnings)["path"]);
        Assert.Equal(["/steps/0/fields/nothing"], result.Kept);
    }

    [Fact]
    public async Task A_computed_values_whole_key_is_not_a_renamed_fields_earlier_key()
    {
        var schema = new SchemaManifest
        {
            Types =
            [
                new ManifestType
                {
                    Key = "story", Name = "Story", Kind = "entry",
                    Fields = [new ManifestField { Key = "lead", Kind = "asset", RenamedFrom = ["hero"] }],
                    Computed = [new ManifestField { Key = "hero", Kind = "text" }],
                },
            ],
        };

        var result = await RemoveAsync(Plan(Story(new JsonObject { ["hero"] = Asset("bad.jpg") })), [Refused("bad.jpg")], schema);

        Assert.Equal(["/steps/0/fields/hero"], result.Kept);
        Assert.Empty(result.Warnings);
    }
}
